using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;

namespace DshTia
{
    public static class LadderEditor
    {
        private class Net
        {
            public XElement Root;
            public XElement Parts;
            public XElement Wires;
            public XNamespace Ns;
            public int Number;
        }

        public static object Handle(Dictionary<string, object> req)
        {
            TiaSession.RequireProject();
            TiaTarget plc = TiaSession.ResolvePlc(J.Str(req, "plc", ""));
            PlcBlockRef blockRef = TiaSession.FindPlcBlock((PlcSoftware)plc.Software, J.Str(req, "block", ""));
            string op = J.Str(req, "op", "inspect").ToLowerInvariant();
            string work = (string)TiaSession.NewWorkDir("ladder-" + TiaSession.SafeFileName(op));
            string originalPath = Path.Combine(work, "original.xml");
            try
            {
                blockRef.Block.Export(new FileInfo(originalPath), ExportOptions.WithDefaults);
            }
            catch (Exception ex)
            {
                if (ex.Message.IndexOf("Inconsistent", StringComparison.OrdinalIgnoreCase) < 0)
                    throw new BridgeException("BLOCK_EXPORT_FAILED", "Cannot export block '" + blockRef.Path + "': " + ex.Message);
                // A converted or partially built project can have inconsistent PLC objects until
                // the PLC is compiled once. Compile, then retry the export for this read-only call.
                TiaSession.Compile(plc.Software, true);
                try
                {
                    blockRef.Block.Export(new FileInfo(originalPath), ExportOptions.WithDefaults);
                }
                catch (Exception again)
                {
                    throw new BridgeException("BLOCK_NOT_EXPORTABLE", "Block '" + blockRef.Path + "' cannot be exported even after compiling the PLC. Resolve compile errors in TIA Portal or compile the project manually, then retry. " + again.Message);
                }
            }
            XDocument doc = XDocument.Load(originalPath, LoadOptions.PreserveWhitespace);
            if (op == "export") return ExportXml(blockRef, originalPath, req);
            if (op == "import") return ImportXml(plc, blockRef, originalPath, work, req);
            List<Net> nets = GetNets(doc);
            string metaText = J.Str(req, "kind", "");
            if (op == "inspect") return Inspect(blockRef, nets, req);
            if (op == "set_contact_negated" || op == "set_coil_negated")
            {
                var details = SetNegated(nets, req, op == "set_coil_negated");
                return Apply(plc, blockRef, doc, originalPath, work, op, details);
            }
            if (op == "set_operand")
            {
                var details = SetOperand(nets, req);
                return Apply(plc, blockRef, doc, originalPath, work, op, details);
            }
            if (op == "set_constant")
            {
                var details = SetConstant(nets, req);
                return Apply(plc, blockRef, doc, originalPath, work, op, details);
            }
            if (op == "add_series_contact" || op == "add_parallel_contact")
            {
                var details = AddContact(nets, req, op == "add_parallel_contact");
                return Apply(plc, blockRef, doc, originalPath, work, op, details);
            }
            if (op == "add_call")
            {
                var details = AddCall(plc, blockRef, doc, nets, req);
                return Apply(plc, blockRef, doc, originalPath, work, op, details);
            }
            throw new BridgeException("UNKNOWN_OPERATION", "Unknown ladder operation: " + op +
                ". Supported: inspect, export, import, add_call, set_contact_negated, set_coil_negated, set_operand, set_constant, add_series_contact, add_parallel_contact.");
        }

        private static object ExportXml(PlcBlockRef blockRef, string originalPath, Dictionary<string, object> req)
        {
            string output = J.Str(req, "outputPath", "");
            if (string.IsNullOrWhiteSpace(output))
            {
                string name = TiaSession.SafeFileName(blockRef.Name) + "-" +
                    DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".xml";
                output = Path.Combine(TiaSession.DataDir, "export", name);
            }
            else
            {
                output = TiaSession.ExpandPath(output);
            }
            string parent = Path.GetDirectoryName(output);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(originalPath, output, true);
            return J.Map("block", blockRef.Path, "language", blockRef.Block.ProgrammingLanguage.ToString(),
                "xmlFile", output, "bytes", new FileInfo(output).Length,
                "note", "Native TIA Portal SIMATIC ML export for inspection or backup. Use action=import with careful review; a normal ladder edit is safer through the other actions.");
        }

        private static object ImportXml(TiaTarget plc, PlcBlockRef blockRef, string originalPath, string work, Dictionary<string, object> req)
        {
            string input = J.Str(req, "xmlFile", "");
            if (string.IsNullOrWhiteSpace(input))
                throw new BridgeException("XML_FILE_REQUIRED", "xmlFile is required for import. Export a backup first and edit the native SIMATIC ML ladder XML.");
            string full = TiaSession.ExpandPath(input);
            if (!File.Exists(full)) throw new BridgeException("XML_FILE_NOT_FOUND", "Ladder XML file was not found: " + full);
            XDocument incoming;
            try { incoming = XDocument.Load(full, LoadOptions.PreserveWhitespace); }
            catch (Exception ex) { throw new BridgeException("XML_INVALID", "Cannot parse ladder XML: " + ex.Message, ex.ToString()); }
            var blocks = incoming.Root.Elements().Where(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal)).ToList();
            if (blocks.Count != 1)
                throw new BridgeException("XML_BLOCK_COUNT", "The file must contain exactly one top-level PLC block (the native single-block export shape); found " + blocks.Count + ".");
            XElement attr = Child(blocks[0], "AttributeList");
            string name = attr == null ? null : (Child(attr, "Name") == null ? null : Child(attr, "Name").Value);
            string lang = attr == null ? null : (Child(attr, "ProgrammingLanguage") == null ? null : Child(attr, "ProgrammingLanguage").Value);
            if (!TiaSession.Eq(name, blockRef.Name))
                throw new BridgeException("XML_BLOCK_MISMATCH", "The XML describes block '" + name + "' but the target is '" + blockRef.Name + "'. To create another block, use another supported operation; import only replaces the named target.");
            if (!TiaSession.Eq(lang, "LAD"))
                throw new BridgeException("XML_NOT_LADDER", "The XML block language is '" + lang + "'; import accepts native LAD XML only.");
            var nets = incoming.Descendants().Where(e => e.Name.LocalName == "FlgNet").ToList();
            if (nets.Count == 0)
                throw new BridgeException("XML_EMPTY_LADDER", "The XML contains no non-empty ladder network. Editing an empty network is not supported by import.");
            return Apply(plc, blockRef, incoming, originalPath, work, "import",
                J.Map("xmlFile", full, "bytes", new FileInfo(full).Length, "networkCount", nets.Count));
        }

        private static List<Net> GetNets(XDocument doc)
        {
            var nets = new List<Net>();
            int i = 0;
            foreach (XElement flg in doc.Descendants().Where(e => e.Name.LocalName == "FlgNet"))
            {
                i++;
                XElement parts = flg.Elements().FirstOrDefault(e => e.Name.LocalName == "Parts");
                XElement wires = flg.Elements().FirstOrDefault(e => e.Name.LocalName == "Wires");
                if (parts == null || wires == null) continue;
                nets.Add(new Net { Root = flg, Parts = parts, Wires = wires, Ns = flg.Name.Namespace, Number = i });
            }
            if (nets.Count == 0) throw new BridgeException("NOT_LADDER", "This block contains no ladder (FlgNet) networks. Only LAD blocks are supported.");
            return nets;
        }

        private static string Attr(XElement e, string name)
        {
            XAttribute a = e.Attribute(name);
            return a == null ? null : a.Value;
        }

        private static XElement Child(XElement e, string local)
        {
            return e.Elements().FirstOrDefault(x => x.Name.LocalName == local);
        }

        private static IEnumerable<XElement> Kids(XElement e, string local)
        {
            return e.Elements().Where(x => x.Name.LocalName == local);
        }

        private static string AccessName(XElement access)
        {
            if (access == null) return null;
            XElement constant = Child(access, "Constant");
            if (constant != null) return Convert.ToString(Child(constant, "ConstantValue") == null ? "" : Child(constant, "ConstantValue").Value, CultureInfo.InvariantCulture);
            XElement sym = Child(access, "Symbol");
            if (sym == null) return "";
            var parts = new List<string>();
            foreach (XElement c in Kids(sym, "Component"))
            {
                string one = Attr(c, "Name") ?? "";
                foreach (XElement idx in c.Descendants().Where(x => x.Name.LocalName == "Access"))
                {
                    XElement cc = Child(idx, "Constant");
                    if (cc == null) continue;
                    XElement cv = Child(cc, "ConstantValue");
                    one += "[" + (cv == null ? "?" : cv.Value) + "]";
                }
                parts.Add(one);
            }
            return string.Join(".", parts.ToArray());
        }

        private static string AccessBaseName(XElement access)
        {
            XElement sym = access == null ? null : Child(access, "Symbol");
            if (sym == null) return "";
            return string.Join(".", Kids(sym, "Component").Select(c => Attr(c, "Name") ?? "").ToArray());
        }

        private static string StripScope(string value)
        {
            string s = (value ?? "").Trim();
            if (s.StartsWith("global:", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("local:", StringComparison.OrdinalIgnoreCase)) s = s.Substring(6);
            return s.Trim();
        }

        private static string StripIndexes(string value)
        {
            return System.Text.RegularExpressions.Regex.Replace(value ?? "", @"\[[^\]]*\]", "");
        }

        private static string AccessDisplay(XElement access)
        {
            XElement constant = access == null ? null : Child(access, "Constant");
            if (constant != null)
                return "constant:" + (Child(constant, "ConstantType") == null ? "" : Child(constant, "ConstantType").Value) + " " + (Child(constant, "ConstantValue") == null ? "" : Child(constant, "ConstantValue").Value);
            string scope = Attr(access, "Scope");
            return (scope == "LocalVariable" ? "local:" : "global:") + AccessName(access);
        }

        private static Dictionary<string, XElement> AccessMap(Net n)
        {
            var map = new Dictionary<string, XElement>();
            foreach (XElement p in n.Parts.Elements())
            {
                if (p.Name.LocalName != "Access") continue;
                string uid = Attr(p, "UId");
                if (uid != null) map[uid] = p;
            }
            return map;
        }

        private static XElement WireWithNameCon(Net n, string uid, string pin)
        {
            return n.Wires.Elements().FirstOrDefault(w => Kids(w, "NameCon").Any(c => Attr(c, "UId") == uid && Attr(c, "Name") == pin));
        }

        private static string PinOperand(Net n, string uid, string pin, Dictionary<string, XElement> accesses)
        {
            XElement w = WireWithNameCon(n, uid, pin);
            if (w == null) return null;
            XElement ic = Kids(w, "IdentCon").FirstOrDefault();
            if (ic == null) return null;
            string au = Attr(ic, "UId");
            XElement a;
            if (au != null && accesses.TryGetValue(au, out a)) return AccessDisplay(a);
            return null;
        }

        private static object PinConnection(Net n, string uid, string pin, Dictionary<string, XElement> accesses)
        {
            XElement w = WireWithNameCon(n, uid, pin);
            if (w == null) return null;
            if (Kids(w, "Powerrail").Any()) return "powerrail";
            if (Kids(w, "OpenCon").Any()) return null;
            XElement ic = Kids(w, "IdentCon").FirstOrDefault();
            if (ic != null)
            {
                string au = Attr(ic, "UId");
                XElement a;
                if (au != null && accesses.TryGetValue(au, out a)) return AccessDisplay(a);
                return null;
            }
            // Other connection kinds (for example a box output) are reported by
            // their XML element name instead of being silently shown as unconnected.
            XElement other = w.Elements().FirstOrDefault(e => e.Name.LocalName != "NameCon");
            return other == null ? null : "other:" + other.Name.LocalName;
        }

        private static bool IsNegated(XElement part)
        {
            return part.Elements().Any(e => e.Name.LocalName == "Negated" && Attr(e, "Name") == "operand");
        }

        private static bool IsCoil(XElement p)
        {
            if (p.Name.LocalName != "Part") return false;
            string nm = Attr(p, "Name") ?? "";
            return nm == "Coil" || nm == "SCoil" || nm == "RCoil";
        }

        private static bool IsContact(XElement p)
        {
            return p.Name.LocalName == "Part" && Attr(p, "Name") == "Contact";
        }

        private static object Inspect(PlcBlockRef blockRef, List<Net> nets, Dictionary<string, object> req)
        {
            int which = J.Int(req, "network", 0);
            var output = new List<object>();
            foreach (Net n in nets)
            {
                if (which > 0 && which != n.Number) continue;
                var acc = AccessMap(n);
                var contacts = new List<object>();
                var coils = new List<object>();
                var calls = new List<object>();
                int contactIndex = 0, coilIndex = 0, callIndex = 0, otherIndex = 0;
                foreach (XElement p in n.Parts.Elements())
                {
                    if (p.Name.LocalName == "Access") continue;
                    if (IsContact(p))
                    {
                        contactIndex++;
                        contacts.Add(J.Map("index", contactIndex, "uid", Attr(p, "UId"), "operand", PinOperand(n, Attr(p, "UId"), "operand", acc), "negated", IsNegated(p)));
                    }
                    else if (IsCoil(p))
                    {
                        coilIndex++;
                        coils.Add(J.Map("index", coilIndex, "uid", Attr(p, "UId"), "kind", Attr(p, "Name"), "operand", PinOperand(n, Attr(p, "UId"), "operand", acc), "negated", IsNegated(p)));
                    }
                    else if (p.Name.LocalName == "Call")
                    {
                        callIndex++;
                        XElement ci = Child(p, "CallInfo");
                        string callUid = Attr(p, "UId");
                        var pins = new List<object>();
                        if (ci != null)
                        {
                            foreach (XElement param in Kids(ci, "Parameter"))
                            {
                                string pin = Attr(param, "Name");
                                pins.Add(J.Map("name", pin, "section", Attr(param, "Section"), "type", Attr(param, "Type"),
                                    "connection", PinConnection(n, callUid, pin, acc)));
                            }
                        }
                        calls.Add(J.Map("index", callIndex, "uid", callUid,
                            "name", ci == null ? null : Attr(ci, "Name"),
                            "blockType", ci == null ? null : Attr(ci, "BlockType"),
                            "en", PinConnection(n, callUid, "en", acc), "pins", pins));
                    }
                    else otherIndex++;
                }
                var network = J.Map("network", n.Number, "contacts", contacts, "coils", coils, "calls", calls,
                    "otherPartCount", otherIndex, "accessCount", acc.Count);
                if (which == n.Number)
                {
                    network["accesses"] = n.Parts.Elements().Where(p => p.Name.LocalName == "Access").Select(p => J.Map("uid", Attr(p, "UId"), "display", AccessDisplay(p))).ToList();
                }
                output.Add(network);
            }
            if (which > 0 && output.Count == 0) throw new BridgeException("NETWORK_NOT_FOUND", "Network " + which + " does not exist; the block has " + nets.Count + " networks.");
            var block = J.Map("name", blockRef.Name, "path", blockRef.Path, "networkCount", nets.Count,
                "languages", blockRef.Block.ProgrammingLanguage.ToString());
            return J.Map("block", block, "networks", output,
                "note", "Indexes and uids are scoped to this network. Calls include their block type, en, and each pin's section/type/connection, so a ladder call can be verified without parsing XML. Call inspect with network=N to include access lists. Nothing was modified.");
        }

        private static Net GetNet(List<Net> nets, int number)
        {
            if (number <= 0) throw new BridgeException("NETWORK_REQUIRED", "network (1-based) is required for this operation.");
            Net n = nets.FirstOrDefault(x => x.Number == number);
            if (n == null) throw new BridgeException("NETWORK_NOT_FOUND", "Network " + number + " does not exist; the block has " + nets.Count + " networks.");
            return n;
        }

        private static XElement FindPart(List<Net> nets, Dictionary<string, object> req, bool coil, out Net found)
        {
            string uid = J.Str(req, "uid", "");
            if (string.IsNullOrEmpty(uid)) throw new BridgeException("UID_REQUIRED", "uid is required. Use inspect to read contact/coil uids.");
            int network = J.Int(req, "network", 0);
            var hits = new List<KeyValuePair<Net, XElement>>();
            foreach (Net n in nets)
            {
                if (network > 0 && n.Number != network) continue;
                foreach (XElement p in n.Parts.Elements())
                {
                    if ((coil ? IsCoil(p) : IsContact(p)) && Attr(p, "UId") == uid) hits.Add(new KeyValuePair<Net, XElement>(n, p));
                }
            }
            if (hits.Count == 0) throw new BridgeException("PART_NOT_FOUND", "No matching " + (coil ? "coil" : "normal contact") + " with uid=" + uid + (network > 0 ? " in network " + network : "") + ".");
            if (hits.Count > 1) throw new BridgeException("PART_AMBIGUOUS", "uid=" + uid + " occurs in more than one network; pass network.");
            found = hits[0].Key;
            return hits[0].Value;
        }

        private static object SetNegated(List<Net> nets, Dictionary<string, object> req, bool coil)
        {
            Net n;
            XElement part = FindPart(nets, req, coil, out n);
            bool want = J.Bool(req, "negated", true);
            bool has = IsNegated(part);
            if (want && !has)
                part.AddFirst(new XElement(n.Ns + "Negated", new XAttribute("Name", "operand")));
            else if (!want && has)
                part.Elements().Where(e => e.Name.LocalName == "Negated" && Attr(e, "Name") == "operand").Remove();
            return J.Map("network", n.Number, "uid", Attr(part, "UId"), "kind", Attr(part, "Name"), "negated", want, "changed", want != has);
        }

        private static object SetOperand(List<Net> nets, Dictionary<string, object> req)
        {
            string oldVal = J.Str(req, "old", "");
            string newVal = J.Str(req, "new", "");
            string uid = J.Str(req, "uid", "");
            int which = J.Int(req, "network", 0);
            if (string.IsNullOrEmpty(oldVal) && string.IsNullOrEmpty(uid)) throw new BridgeException("TARGET_REQUIRED", "Pass old (operand name) or uid, network, and new (new operand name).");
            if (string.IsNullOrEmpty(newVal)) throw new BridgeException("NEW_REQUIRED", "new is required");
            if (newVal.IndexOf('[') >= 0 || newVal.IndexOf(']') >= 0) throw new BridgeException("OPERAND_SHAPE", "new must be a base symbol path without array subscripts; existing array indexes are preserved.");
            string oldNorm = StripScope(oldVal);
            string oldBase = StripIndexes(oldNorm);
            newVal = StripScope(newVal);
            // A direct PLC operand such as "I0.6 手/自动按钮" is one Symbol
            // Component even though its address contains a dot. Only symbolic
            // DB/UDT member paths are split into multiple components.
            bool directAddress = System.Text.RegularExpressions.Regex.IsMatch(newVal, @"^%?[IQM][A-Z]?\d+(\.\d+)?(?:\s|$)");
            string[] segs = directAddress ? new string[] { newVal } : newVal.Split('.');
            var changed = new List<object>();
            foreach (Net n in nets)
            {
                if (which > 0 && n.Number != which) continue;
                foreach (XElement a in n.Parts.Elements().Where(p => p.Name.LocalName == "Access"))
                {
                    if (Attr(a, "Scope") != "GlobalVariable" && Attr(a, "Scope") != "LocalVariable") continue;
                    bool match = (!string.IsNullOrEmpty(uid) && Attr(a, "UId") == uid) ||
                        (string.IsNullOrEmpty(uid) && (TiaSession.Eq(AccessName(a), oldNorm) || TiaSession.Eq(AccessBaseName(a), oldNorm) || TiaSession.Eq(AccessBaseName(a), oldBase)));
                    if (!match) continue;
                    XElement sym = Child(a, "Symbol");
                    XElement[] comps = sym == null ? new XElement[0] : Kids(sym, "Component").ToArray();
                    if (comps.Length == 0) throw new BridgeException("OPERAND_SHAPE", "Access " + Attr(a, "UId") + " has no editable symbol components.");
                    if (comps.Length != segs.Length)
                        throw new BridgeException("OPERAND_SHAPE", "new has " + segs.Length + " dot-separated parts but operand " + AccessName(a) + " has " + comps.Length + ". Keep the same symbol depth (array indexes are preserved).");
                    string before = AccessName(a);
                    for (int i = 0; i < comps.Length; i++) comps[i].SetAttributeValue("Name", segs[i]);
                    changed.Add(J.Map("network", n.Number, "uid", Attr(a, "UId"), "scope", Attr(a, "Scope"), "from", before, "to", newVal));
                }
            }
            if (changed.Count == 0) throw new BridgeException("OPERAND_NOT_FOUND", "No global/local variable access matched old='" + oldVal + "' uid='" + uid + "' in the selected network(s).");
            return J.Map("changed", changed);
        }

        private static object SetConstant(List<Net> nets, Dictionary<string, object> req)
        {
            string uid = J.Str(req, "uid", "");
            if (string.IsNullOrEmpty(uid)) throw new BridgeException("UID_REQUIRED", "uid is required");
            int which = J.Int(req, "network", 0);
            if (which <= 0) throw new BridgeException("NETWORK_REQUIRED", "network is required for set_constant");
            Net n = GetNet(nets, which);
            XElement a = n.Parts.Elements().FirstOrDefault(p => p.Name.LocalName == "Access" && Attr(p, "UId") == uid);
            if (a == null || Child(a, "Constant") == null) throw new BridgeException("ACCESS_NOT_FOUND", "No literal constant access with uid=" + uid + " in network " + which);
            string value = J.Str(req, "value", "");
            if (value == null) value = "";
            if (value.Length == 0) throw new BridgeException("VALUE_REQUIRED", "value is required for set_constant.");
            string type = J.Str(req, "constantType", "");
            XElement c = Child(a, "Constant");
            if (!string.IsNullOrEmpty(type)) Child(c, "ConstantType").SetValue(type);
            Child(c, "ConstantValue").SetValue(value);
            return J.Map("network", n.Number, "uid", uid, "constantType", Child(c, "ConstantType").Value, "value", value, "changed", true);
        }

        private static int MaxUid(List<Net> nets)
        {
            int max = 0;
            // Openness export can repeat small UIds across networks, but a newly
            // created object must not reuse a UId that exists anywhere else in
            // the block. Otherwise Import resolves the new wire to an unrelated
            // network's object (observed with a new Wire UId=84 colliding with
            // network 6). Allocate new UIds above the block-wide maximum.
            foreach (Net other in nets)
            {
                foreach (XElement e in other.Root.DescendantsAndSelf())
                {
                    string u = Attr(e, "UId");
                    int v;
                    if (u != null && int.TryParse(u, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v > max) max = v;
                }
            }
            return max;
        }

        private static XElement MakeAccess(List<Net> nets, Net n, string scope, string operand, string uid)
        {
            if (scope != "GlobalVariable" && scope != "LocalVariable") throw new BridgeException("INVALID_SCOPE", "scope must be GlobalVariable or LocalVariable");
            operand = StripScope(operand);
            if (string.IsNullOrEmpty(operand)) throw new BridgeException("OPERAND_REQUIRED", "operand is required for the new contact");
            // Reuse a symbol already present anywhere in this block. That preserves
            // exact symbol-component boundaries (PLC tags may contain dots) and
            // any array-index structure, even when this network doesn't use it yet.
            XElement original = null;
            foreach (Net other in nets)
            {
                original = other.Parts.Elements().FirstOrDefault(p => p.Name.LocalName == "Access" && Attr(p, "Scope") == scope && TiaSession.Eq(AccessName(p), operand));
                if (original != null) break;
            }
            XElement a;
            if (original != null)
            {
                a = new XElement(original);
                a.SetAttributeValue("UId", uid);
            }
            else
            {
                if (operand.IndexOf('[') >= 0) throw new BridgeException("OPERAND_UNKNOWN_ARRAY", "Array operands must already appear in this block so their index structure can be cloned. Use inspect access names or a simple tag.");
                XElement sym = new XElement(n.Ns + "Symbol");
                bool directAddress = System.Text.RegularExpressions.Regex.IsMatch(operand, @"^%?[IQM][A-Z]?\d+(\.\d+)?(?:\s|$)");
                string[] parts = directAddress ? new string[] { operand } : operand.Split('.');
                foreach (string seg in parts)
                    sym.Add(new XElement(n.Ns + "Component", new XAttribute("Name", seg)));
                a = new XElement(n.Ns + "Access", new XAttribute("Scope", scope), new XAttribute("UId", uid), sym);
            }
            return a;
        }

        private static Dictionary<string, string> CanonicalizeUids(Net n)
        {
            // TIA Portal numbers every FlgNet definition from 21 in document
            // order: Access nodes first, then the instructions in wiring order,
            // then wires. A network patch that merely appends new high UIds can
            // be rejected even when all references look correct. Renumber this
            // network's definitions and references densely so the inserted
            // contact and the two new wires have the same shape as a native
            // export. Do not touch other networks: native exports may reuse
            // UIds in them, and only the edited network is re-imported here.
            var definitions = new List<XElement>();
            definitions.AddRange(n.Parts.Elements().Where(e => Attr(e, "UId") != null));
            definitions.AddRange(n.Wires.Elements().Where(e => Attr(e, "UId") != null));
            var map = new Dictionary<string, string>();
            int next = 21;
            foreach (XElement d in definitions)
            {
                string old = Attr(d, "UId");
                if (map.ContainsKey(old))
                    throw new BridgeException("UID_DUPLICATE", "Network " + n.Number + " contains more than one object with UId=" + old + "; cannot safely patch it.");
                map[old] = (next++).ToString(CultureInfo.InvariantCulture);
            }
            foreach (XElement e in n.Root.DescendantsAndSelf())
            {
                XAttribute a = e.Attribute("UId");
                if (a == null) continue;
                string mapped;
                if (map.TryGetValue(a.Value, out mapped)) a.Value = mapped;
            }
            return map;
        }

        private static object AddContact(List<Net> nets, Dictionary<string, object> req, bool parallel)
        {
            Net n;
            XElement target = FindPart(nets, req, false, out n);
            string targetUid = Attr(target, "UId");
            string operand = J.Str(req, "operand", "");
            string scope = J.Str(req, "scope", "GlobalVariable");
            int next = MaxUid(nets) + 1;
            string accessUid = next.ToString(CultureInfo.InvariantCulture);
            string partUid = (next + 1).ToString(CultureInfo.InvariantCulture);
            string wireA = (next + 2).ToString(CultureInfo.InvariantCulture);
            string orPartUid = (next + 3).ToString(CultureInfo.InvariantCulture);
            string wireAfterOr = (next + 4).ToString(CultureInfo.InvariantCulture);
            string wireOperand = (next + 5).ToString(CultureInfo.InvariantCulture);
            XElement access = MakeAccess(nets, n, scope, operand, accessUid);
            XElement part = new XElement(n.Ns + "Part", new XAttribute("Name", "Contact"), new XAttribute("UId", partUid));
            if (J.Bool(req, "negated", false)) part.Add(new XElement(n.Ns + "Negated", new XAttribute("Name", "operand")));
            // SIMATIC ML lays out all Access elements before all Part elements.
            // Appending an Access after existing Parts makes the importer
            // misresolve UIDs/connections even though the XML is well-formed.
            XElement firstPart = n.Parts.Elements().FirstOrDefault(e => e.Name.LocalName == "Part");
            if (firstPart != null) firstPart.AddBeforeSelf(access);
            else n.Parts.Add(access);
            // A contact in series must appear after the logic that feeds it and
            // before the logic it feeds. Appending it at the end of Parts puts
            // the graph out of order; insert it just after its reference contact
            // (for a parallel branch both contacts sit at the same dependency
            // level). The access has already been placed ahead of all Part nodes.
            target.AddAfterSelf(part);
            if (!parallel)
            {
                XElement outWire = WireWithNameCon(n, targetUid, "out");
                if (outWire == null) throw new BridgeException("WIRE_NOT_FOUND", "The target contact's out connection was not found");
                var downstream = outWire.Elements().Where(e => !(e.Name.LocalName == "NameCon" && Attr(e, "UId") == targetUid && Attr(e, "Name") == "out")).ToList();
                foreach (XElement e in downstream) e.Remove();
                // Keep the target's original out wire alive by connecting it to the
                // new contact's in pin. Saved XML wires may carry several NameCon
                // branches; a separate link wire would leave this original wire
                // with a single endpoint, which Openness rejects on import.
                outWire.Add(new XElement(n.Ns + "NameCon", new XAttribute("UId", partUid), new XAttribute("Name", "in")));
                // A Wire's first NameCon is its source; all following NameCons
                // are destinations. The new contact's out pin must lead the new
                // wire. (Putting it last makes TIA read the downstream 'pre' pin
                // as the source and the contact's 'out' as an invalid input.)
                XElement nextWire = new XElement(n.Ns + "Wire", new XAttribute("UId", wireA),
                    new XElement(n.Ns + "NameCon", new XAttribute("UId", partUid), new XAttribute("Name", "out")));
                foreach (XElement e in downstream) nextWire.Add(e);
                n.Wires.Add(nextWire);
            }
            else
            {
                XElement inWire = WireWithNameCon(n, targetUid, "in");
                XElement outWire = WireWithNameCon(n, targetUid, "out");
                if (inWire == null || outWire == null) throw new BridgeException("WIRE_NOT_FOUND", "The target contact's in/out connections were not both found");
                if (ReferenceEquals(inWire, outWire))
                    throw new BridgeException("WIRE_SELF_LOOP", "The target contact's in and out pins share one wire; a parallel branch cannot be added safely.");
                // Parallel paths are merged by a real LAD OR box (O, Card=2).
                // TIA rejects a wire carrying two output sources. Keep the
                // original target in the common input wire, then collect
                // target.out and newContact.out in in1/in2 and send out onward.
                var downstream = outWire.Elements().Where(e => !(e.Name.LocalName == "NameCon" && Attr(e, "UId") == targetUid && Attr(e, "Name") == "out")).ToList();
                foreach (XElement e in downstream) e.Remove();
                XElement orPart = new XElement(n.Ns + "Part", new XAttribute("Name", "O"), new XAttribute("UId", orPartUid),
                    new XElement(n.Ns + "TemplateValue", new XAttribute("Name", "Card"), new XAttribute("Type", "Cardinality"), "2"));
                part.AddAfterSelf(orPart);
                outWire.Add(new XElement(n.Ns + "NameCon", new XAttribute("UId", orPartUid), new XAttribute("Name", "in1")));
                n.Wires.Add(new XElement(n.Ns + "Wire", new XAttribute("UId", wireA),
                    new XElement(n.Ns + "NameCon", new XAttribute("UId", partUid), new XAttribute("Name", "out")),
                    new XElement(n.Ns + "NameCon", new XAttribute("UId", orPartUid), new XAttribute("Name", "in2"))));
                XElement afterOr = new XElement(n.Ns + "Wire", new XAttribute("UId", wireAfterOr),
                    new XElement(n.Ns + "NameCon", new XAttribute("UId", orPartUid), new XAttribute("Name", "out")));
                foreach (XElement e in downstream) afterOr.Add(e);
                n.Wires.Add(afterOr);
                inWire.Add(new XElement(n.Ns + "NameCon", new XAttribute("UId", partUid), new XAttribute("Name", "in")));
            }
            // Both a series and a parallel contact need an operand-pin connection to
            // the Access part. Omitting this in the series case leaves a dangling pin
            // that Openness rejects (or the PLC compiler reports as an error).
            n.Wires.Add(new XElement(n.Ns + "Wire", new XAttribute("UId", wireOperand),
                new XElement(n.Ns + "IdentCon", new XAttribute("UId", accessUid)),
                new XElement(n.Ns + "NameCon", new XAttribute("UId", partUid), new XAttribute("Name", "operand"))));
            // TIA renumbers every definition in the network on import (Access
            // elements first, then Parts in document order, then Wires). Apply
            // the same dense numbering here so our response and the TIA
            // compiler use identical UIds.
            var uidMap = CanonicalizeUids(n);
            return J.Map("network", n.Number, "afterUid", uidMap[targetUid], "newContactUid", uidMap[partUid], "operand", operand, "scope", scope, "parallel", parallel, "negated", J.Bool(req, "negated", false), "changed", true);
        }

        private static object AddCall(TiaTarget plc, PlcBlockRef blockRef, XDocument doc, List<Net> nets, Dictionary<string, object> req)
        {
            string callee = J.Str(req, "callee", "").Trim();
            if (callee.Length == 0)
                throw new BridgeException("CALL_TARGET_REQUIRED", "callee is required for add_call. Pass the name of an existing FC.");
            PlcSoftware software = (PlcSoftware)plc.Software;
            PlcBlockRef calleeRef = TiaSession.FindPlcBlock(software, callee);
            string targetDir = (string)TiaSession.NewWorkDir("callee-" + TiaSession.SafeFileName(calleeRef.Name));
            string targetPath = Path.Combine(targetDir, "callee.xml");
            calleeRef.Block.Export(new FileInfo(targetPath), ExportOptions.WithDefaults);
            XDocument targetDoc = XDocument.Load(targetPath, LoadOptions.PreserveWhitespace);
            XElement calleeRoot = targetDoc.Root.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal));
            if (calleeRoot == null || calleeRoot.Name.LocalName != "SW.Blocks.FC")
                throw new BridgeException("CALL_TARGET_TYPE", "add_call currently creates calls to an existing FC only. '" + calleeRef.Path + "' is " + (calleeRoot == null ? "not a PLC block" : calleeRoot.Name.LocalName) + ". For an FB, export/import a reviewed LAD XML or use TIA Portal.");

            XElement sections = targetDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Sections");
            if (sections == null)
                throw new BridgeException("CALL_INTERFACE_MISSING", "The target FC export has no interface sections, so its call pins cannot be determined safely.");
            var callable = new List<Dictionary<string, string>>();
            var paramByName = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement section in Kids(sections, "Section"))
            {
                string sectionName = Attr(section, "Name") ?? "";
                var members = Kids(section, "Member").ToList();
                if (sectionName.Equals("InOut", StringComparison.OrdinalIgnoreCase) && members.Count > 0)
                    throw new BridgeException("CALL_INOUT_UNSUPPORTED", "add_call does not yet wire InOut parameters. Bind simple Input/Output FC parameters, or edit the native LAD XML.");
                if (sectionName.Equals("Return", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (XElement m in members)
                        if (!TiaSession.Eq(Attr(m, "Datatype"), "Void"))
                            throw new BridgeException("CALL_RETURN_UNSUPPORTED", "add_call currently supports FC with a Void return only. This FC returns " + Attr(m, "Datatype") + "; call it through reviewed LAD XML.");
                }
                if (!sectionName.Equals("Input", StringComparison.OrdinalIgnoreCase) &&
                    !sectionName.Equals("Output", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (XElement m in members)
                {
                    string name = Attr(m, "Name") ?? "";
                    string type = Attr(m, "Datatype") ?? "";
                    if (name.Length == 0 || type.Length == 0)
                        throw new BridgeException("CALL_INTERFACE_UNSUPPORTED", "The FC contains an unnamed or untyped parameter in its " + sectionName + " section.");
                    if (m.Elements().Any() || name.IndexOf('.') >= 0)
                        throw new BridgeException("CALL_INTERFACE_UNSUPPORTED", "add_call only supports scalar FC pins. Pin '" + name + "' (" + type + ") is structured or composite; use reviewed LAD XML for that FC.");
                    if (paramByName.ContainsKey(name))
                        throw new BridgeException("CALL_INTERFACE_DUPLICATE", "The FC interface has duplicate pin name '" + name + "'.");
                    var p = new Dictionary<string, string> { { "name", name }, { "section", sectionName }, { "type", type } };
                    callable.Add(p);
                    paramByName[name] = p;
                }
            }

            var boundByPin = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            object raw = J.Get(req, "bindings");
            if (raw != null && !(raw is string) && raw is IEnumerable)
            {
                foreach (object item in (IEnumerable)raw)
                {
                    Dictionary<string, object> b = J.Obj(item);
                    if (b == null)
                        throw new BridgeException("CALL_BINDING_INVALID", "Each bindings entry must be an object: {pin, operand, scope?}.");
                    string pin = J.Str(b, "pin", "").Trim();
                    string operand = J.Str(b, "operand", "").Trim();
                    string scope = J.Str(b, "scope", "GlobalVariable").Trim();
                    if (pin.Length == 0 || operand.Length == 0)
                        throw new BridgeException("CALL_BINDING_INVALID", "Each bindings entry needs a non-empty pin and operand.");
                    if (!paramByName.ContainsKey(pin))
                        throw new BridgeException("CALL_PIN_UNKNOWN", "Pin '" + pin + "' does not exist on FC '" + calleeRef.Name + "'. Available pins: " + string.Join(", ", callable.Select(p => p["name"]).ToArray()) + ".");
                    if (boundByPin.ContainsKey(pin))
                        throw new BridgeException("CALL_BINDING_DUPLICATE", "Pin '" + pin + "' is bound more than once.");
                    if (scope != "GlobalVariable" && scope != "LocalVariable")
                        throw new BridgeException("INVALID_SCOPE", "scope must be GlobalVariable or LocalVariable.");
                    boundByPin[pin] = new Dictionary<string, string> { { "pin", pin }, { "operand", StripScope(operand) }, { "scope", scope } };
                }
            }
            else if (raw != null)
            {
                throw new BridgeException("CALL_BINDING_INVALID", "bindings must be an array of {pin, operand, scope?} objects.");
            }
            var missing = callable.Where(p => !boundByPin.ContainsKey(p["name"])).Select(p => p["name"]).ToList();
            if (missing.Count > 0)
                throw new BridgeException("CALL_BINDINGS_MISSING", "Every Input and Output pin must be wired exactly once. Missing binding(s): " + string.Join(", ", missing.ToArray()) + ". Use tia_ladder inspect on a call to see pin names.");

            // Pick the first unused ladder network and fill its NetworkSource. A
            // typical Main from TIA exports has spare empty CompileUnits after the
            // populated rungs. Reusing that native shell preserves IDs, comments,
            // language and title metadata that the Openness API does not expose.
            var units = doc.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.CompileUnit").ToList();
            XElement emptyUnit = units.FirstOrDefault(u => !u.Descendants().Any(e => e.Name.LocalName == "FlgNet"));
            if (emptyUnit == null)
                throw new BridgeException("NO_EMPTY_NETWORK", "This LAD block has no unused empty network shell. Use action=export/import to add a validated network to the native XML.");
            XElement attr = Child(emptyUnit, "AttributeList");
            XElement source = attr == null ? null : Child(attr, "NetworkSource");
            if (source == null)
                throw new BridgeException("NO_EMPTY_NETWORK", "The available empty CompileUnit has no NetworkSource element.");
            int before = units.TakeWhile(u => u != emptyUnit).SelectMany(u => u.DescendantsAndSelf()).Count(e => e.Name.LocalName == "FlgNet");
            int networkNumber = before + 1;
            XNamespace ns = nets[0].Ns;
            XElement flg = new XElement(ns + "FlgNet");
            XElement parts = new XElement(ns + "Parts");
            XElement wires = new XElement(ns + "Wires");
            flg.Add(parts); flg.Add(wires);

            int nextUid = 21;
            var accessByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var accessByPin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, string> p in callable)
            {
                Dictionary<string, string> b = boundByPin[p["name"]];
                string key = b["scope"] + "|" + b["operand"].ToUpperInvariant();
                string uid;
                if (!accessByKey.TryGetValue(key, out uid))
                {
                    uid = (nextUid++).ToString(CultureInfo.InvariantCulture);
                    accessByKey[key] = uid;
                    parts.Add(MakeAccess(nets, new Net { Ns = ns }, b["scope"], b["operand"], uid));
                }
                accessByPin[p["name"]] = uid;
            }
            string callUid = (nextUid++).ToString(CultureInfo.InvariantCulture);
            XElement callInfo = new XElement(ns + "CallInfo", new XAttribute("Name", calleeRef.Name), new XAttribute("BlockType", "FC"));
            foreach (Dictionary<string, string> p in callable)
                callInfo.Add(new XElement(ns + "Parameter", new XAttribute("Name", p["name"]), new XAttribute("Section", p["section"]), new XAttribute("Type", p["type"])));
            parts.Add(new XElement(ns + "Call", new XAttribute("UId", callUid), callInfo));
            wires.Add(new XElement(ns + "Wire", new XAttribute("UId", (nextUid++).ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "Powerrail"), new XElement(ns + "NameCon", new XAttribute("UId", callUid), new XAttribute("Name", "en"))));
            var pinReport = new List<object>();
            foreach (Dictionary<string, string> p in callable)
            {
                Dictionary<string, string> b = boundByPin[p["name"]];
                string uid = (nextUid++).ToString(CultureInfo.InvariantCulture);
                XElement nameCon = new XElement(ns + "NameCon", new XAttribute("UId", callUid), new XAttribute("Name", p["name"]));
                XElement identCon = new XElement(ns + "IdentCon", new XAttribute("UId", accessByPin[p["name"]]));
                XElement wire = new XElement(ns + "Wire", new XAttribute("UId", uid));
                if (p["section"].Equals("Input", StringComparison.OrdinalIgnoreCase)) { wire.Add(identCon); wire.Add(nameCon); }
                else { wire.Add(nameCon); wire.Add(identCon); }
                wires.Add(wire);
                pinReport.Add(J.Map("pin", p["name"], "section", p["section"], "type", p["type"],
                    "connection", (b["scope"] == "LocalVariable" ? "local:" : "global:") + b["operand"]));
            }
            source.Add(flg);
            return J.Map("added", true, "network", networkNumber, "callee", calleeRef.Path, "calleeLanguage", calleeRef.Block.ProgrammingLanguage.ToString(),
                "callUid", callUid, "en", "powerrail", "pins", pinReport,
                "note", "Added a new ladder rung with an always-enabled FC call. Compile/rollback checks run before this result is returned; inspect the block again before further uid-based edits.");
        }

        private static object Apply(TiaTarget plc, PlcBlockRef blockRef, XDocument doc, string originalPath, string work, string op, object details)
        {
            string modifiedPath = Path.Combine(work, "modified.xml");
            doc.Save(modifiedPath, SaveOptions.DisableFormatting);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string backup = Path.Combine(TiaSession.DataDir, "backups", stamp + "-" + TiaSession.SafeFileName(blockRef.Name) + "-original.xml");
            int n = 1;
            while (File.Exists(backup)) backup = Path.Combine(TiaSession.DataDir, "backups", stamp + "-" + TiaSession.SafeFileName(blockRef.Name) + "-original-" + (++n) + ".xml");
            File.Copy(originalPath, backup, false);
            string modifiedBackup = backup.Replace("-original", "-modified");
            File.Copy(modifiedPath, modifiedBackup, true);

            Dictionary<string, object> baseline = (Dictionary<string, object>)TiaSession.Compile(plc.Software, true);
            bool imported = false;
            Dictionary<string, object> after = null;
            try
            {
                blockRef.Group.Blocks.Import(new FileInfo(modifiedPath), ImportOptions.Override);
                imported = true;
                after = (Dictionary<string, object>)TiaSession.Compile(plc.Software, true);
                List<object> newErrors = TiaSession.NewErrors(baseline, after);
                if (newErrors.Count > 0)
                {
                    blockRef.Group.Blocks.Import(new FileInfo(originalPath), ImportOptions.Override);
                    imported = false;
                    object rollback = null;
                    try { rollback = TiaSession.Compile(plc.Software, true); } catch (Exception rex) { rollback = J.Map("error", rex.Message); }
                    var detailsMap = J.Map("rolledBack", true, "newErrors", newErrors, "baselineErrorCount", baseline["errorCount"],
                        "afterErrorCount", after["errorCount"], "afterWarningCount", after["warningCount"], "rollbackCompile", rollback, "backup", backup);
                    throw new BridgeException("COMPILE_REGRESSION", "The change introduced new compile errors, so the original block was re-imported and the change was rolled back.",
                        detailsMap);
                }
                TiaSession.Dirty = true;
                return J.Map("applied", true, "operation", op, "details", details, "block", blockRef.Path,
                    "verification", J.Map("state", after["state"], "errorCount", after["errorCount"], "warningCount", after["warningCount"],
                        "baselineErrorCount", baseline["errorCount"], "newErrorCount", 0, "warnings", after["warnings"]),
                    "backup", backup, "modifiedBackup", modifiedBackup, "saved", false,
                    "note", "Modified in the open TIA project session. Call tia_project action=save to persist it to disk.");
            }
            catch (BridgeException) { throw; }
            catch (Exception ex)
            {
                string rollbackNote = "";
                if (imported)
                {
                    try { blockRef.Group.Blocks.Import(new FileInfo(originalPath), ImportOptions.Override); rollbackNote = " Original block XML was re-imported."; }
                    catch (Exception rex) { rollbackNote = " ROLLBACK IMPORT FAILED: " + rex.Message + ". Original backup: " + backup; }
                }
                throw new BridgeException("LADDER_IMPORT_FAILED", "Importing the modified ladder block failed: " + ex.Message + rollbackNote + " Modified XML: " + modifiedBackup, ex.ToString());
            }
        }
    }
}
