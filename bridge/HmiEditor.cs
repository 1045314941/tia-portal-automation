using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using Siemens.Engineering;

namespace DshTia
{
    public class ScreenRef
    {
        public object Screen;
        public object Composition;
        public string Path;
        public string Name;
        public bool IsClassic;
    }

    public static class HmiEditor
    {
        public static object Handle(Dictionary<string, object> req)
        {
            TiaSession.RequireProject();
            TiaTarget target = TiaSession.ResolveHmi(J.Str(req, "target", ""));
            bool classic = target.Kind == "hmi-classic";
            List<ScreenRef> refs = GetScreenRefs(target);
            string op = J.Str(req, "op", "inspect").ToLowerInvariant();
            string screenName = J.Str(req, "screen", "");
            if (op == "inspect" && string.IsNullOrEmpty(screenName))
            {
                var list = new List<object>();
                foreach (ScreenRef r in refs)
                {
                    var m = J.Map("name", r.Name, "path", r.Path);
                    object w = TiaSession.GetProp(r.Screen, "Width"); object h = TiaSession.GetProp(r.Screen, "Height");
                    if (w != null) m["width"] = w;
                    if (h != null) m["height"] = h;
                    list.Add(m);
                }
                return J.Map("target", J.Map("name", target.Name, "kind", classic ? "classic" : "unified", "device", target.Device), "screens", list,
                    "note", "Pass screen=<name> to inspect screen items. Nothing was modified.");
            }
            if (string.IsNullOrEmpty(screenName)) throw new BridgeException("SCREEN_REQUIRED", "screen is required for " + op);
            ScreenRef sr = refs.FirstOrDefault(x => TiaSession.Eq(x.Name, screenName) || TiaSession.Eq(x.Path, screenName));
            if (sr == null) throw new BridgeException("SCREEN_NOT_FOUND", "Screen not found: " + screenName + ". Available: " + string.Join(", ", refs.Select(x => x.Name).ToArray()));
            if (op == "inspect") return classic ? InspectClassic(target, sr) : InspectUnified(target, sr);
            if (classic) return HandleClassicEdit(target, sr, op, req);
            return HandleUnifiedEdit(target, sr, op, req);
        }

        public static List<object> GetScreens(TiaTarget target)
        {
            return GetScreenRefs(target).Select(x => x.Screen).ToList();
        }

        public static List<ScreenRef> GetScreenRefs(TiaTarget target)
        {
            var result = new List<ScreenRef>();
            if (target.Kind == "hmi-classic")
            {
                object root = TiaSession.GetProp(target.Software, "ScreenFolder");
                if (root != null) WalkClassicScreens(root, "", result);
            }
            else if (target.Kind == "hmi-unified")
            {
                object comp = TiaSession.GetProp(target.Software, "Screens");
                if (comp == null) throw new BridgeException("UNIFIED_SCREENS_UNAVAILABLE", "The Unified HMI software does not expose Screens.");
                for (int i = 0; i < TiaSession.CountProperty(comp); i++)
                {
                    object s = TiaSession.ItemProperty(comp, i);
                    string name = Convert.ToString(TiaSession.GetProp(s, "Name"));
                    result.Add(new ScreenRef { Screen = s, Composition = comp, Name = name, Path = name, IsClassic = false });
                }
            }
            return result;
        }

        private static void WalkClassicScreens(object folder, string prefix, List<ScreenRef> result)
        {
            object screens = TiaSession.GetProp(folder, "Screens");
            if (screens != null)
            {
                for (int i = 0; i < TiaSession.CountProperty(screens); i++)
                {
                    object s = TiaSession.ItemProperty(screens, i);
                    string name = Convert.ToString(TiaSession.GetProp(s, "Name"));
                    string p = string.IsNullOrEmpty(prefix) ? name : prefix + "/" + name;
                    result.Add(new ScreenRef { Screen = s, Composition = screens, Name = name, Path = p, IsClassic = true });
                }
            }
            object folders = TiaSession.GetProp(folder, "Folders");
            if (folders != null)
            {
                for (int i = 0; i < TiaSession.CountProperty(folders); i++)
                {
                    object sub = TiaSession.ItemProperty(folders, i);
                    string nm = Convert.ToString(TiaSession.GetProp(sub, "Name"));
                    WalkClassicScreens(sub, string.IsNullOrEmpty(prefix) ? nm : prefix + "/" + nm, result);
                }
            }
        }

        private static XElement Child(XElement e, string local)
        {
            return e.Elements().FirstOrDefault(x => x.Name.LocalName == local);
        }

        private static IEnumerable<XElement> Kids(XElement e, string local)
        {
            return e.Elements().Where(x => x.Name.LocalName == local);
        }

        private static string Val(XElement e)
        {
            return e == null ? null : e.Value;
        }

        private static Dictionary<string, object> SimpleAttributes(XElement elem)
        {
            var d = new Dictionary<string, object>();
            XElement attrs = Child(elem, "AttributeList");
            if (attrs == null) return d;
            foreach (XElement a in attrs.Elements())
            {
                if (a.HasElements) continue;
                d[a.Name.LocalName] = a.Value;
            }
            return d;
        }

        private static List<XElement> ClassicItems(XElement screenElem)
        {
            // Classic screens store their controls under ScreenLayer/ObjectList,
            // and mark each control itself with CompositionName="ScreenItems".
            // The enclosing ObjectList has no CompositionName attribute.
            return screenElem.Descendants().Where(e => e.Attribute("ID") != null && Child(e, "AttributeList") != null &&
                (string)e.Attribute("CompositionName") == "ScreenItems" && e.Name.LocalName.StartsWith("Hmi.Screen.", StringComparison.Ordinal)).ToList();
        }

        private static IEnumerable<XElement> ClassicItemTexts(XElement item)
        {
            XElement objectList = item.Elements().FirstOrDefault(e => e.Name.LocalName == "ObjectList");
            if (objectList == null) return Enumerable.Empty<XElement>();
            return objectList.Elements().Where(e => e.Name.LocalName == "MultilingualText");
        }

        private static string ClassicTextValue(XElement multilingualTextItem)
        {
            if (multilingualTextItem == null) return "";
            XElement attrs = Child(multilingualTextItem, "AttributeList");
            XElement txt = attrs == null ? null : Child(attrs, "Text");
            if (txt == null) txt = Child(multilingualTextItem, "Text");
            if (txt == null) return "";
            return txt.Value;
        }

        private static string RichToPlain(string rich)
        {
            if (string.IsNullOrEmpty(rich)) return "";
            string s = Regex.Replace(rich, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"</(p|div|li)>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", "");
            s = HttpUtility.HtmlDecode(s);
            return s.TrimEnd('\r', '\n');
        }

        private static string PlainToRich(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "<body><p/></body>";
            string normalized = plain.Replace("\r\n", "\n").Replace('\r', '\n');
            string encoded = HttpUtility.HtmlEncode(normalized).Replace("\n", "<br/>");
            return "<body><p>" + encoded + "</p></body>";
        }

        // TIA stores HMI display text as a small HTML fragment. Users normally
        // supply plain text; rich text is also accepted when it is explicitly a
        // complete <body> fragment.
        private static string PlainInput(Dictionary<string, object> req)
        {
            if (J.Has(req, "plainText")) return J.Str(req, "plainText", "");
            string t = J.Str(req, "text", "");
            if (t.TrimStart().StartsWith("<body", StringComparison.OrdinalIgnoreCase)) return RichToPlain(t);
            return t;
        }

        private static string RichInput(Dictionary<string, object> req)
        {
            if (J.Has(req, "plainText")) return PlainToRich(J.Str(req, "plainText", ""));
            string t = J.Str(req, "text", "");
            if (t.TrimStart().StartsWith("<body", StringComparison.OrdinalIgnoreCase)) return t;
            return PlainToRich(t);
        }

        private static List<object> ClassicTexts(XElement item, bool full)
        {
            var list = new List<object>();
            foreach (XElement mt in ClassicItemTexts(item))
            {
                if (!full)
                {
                    XElement firstItem = mt.Descendants().FirstOrDefault(e => e.Name.LocalName == "MultilingualTextItem");
                    string raw = ClassicTextValue(firstItem);
                    list.Add(J.Map("composition", (string)mt.Attribute("CompositionName"), "culture", FirstCulture(mt), "text", raw, "plainText", RichToPlain(raw)));
                }
                else
                {
                    var cultures = new List<object>();
                    foreach (XElement mi in mt.Descendants().Where(e => e.Name.LocalName == "MultilingualTextItem"))
                    {
                        string raw = ClassicTextValue(mi);
                        cultures.Add(J.Map("culture", CultureOfClassicItem(mi), "text", raw, "plainText", RichToPlain(raw)));
                    }
                    list.Add(J.Map("composition", (string)mt.Attribute("CompositionName"), "cultures", cultures));
                }
            }
            return list;
        }

        private static string CultureOfClassicItem(XElement mi)
        {
            XElement attrs = Child(mi, "AttributeList");
            if (attrs == null) return "";
            XElement c = Child(attrs, "Culture");
            if (c != null) return c.Value;
            return Val(Child(mi, "Culture")) ?? "";
        }

        private static string FirstCulture(XElement mt)
        {
            XElement mi = mt.Descendants().FirstOrDefault(e => e.Name.LocalName == "MultilingualTextItem");
            return mi == null ? "" : CultureOfClassicItem(mi);
        }

        private static string ClassicItemName(XElement item)
        {
            XElement attrs = Child(item, "AttributeList");
            if (attrs == null) return "";
            return Val(Child(attrs, "ObjectName")) ?? "";
        }

        private static object DescribeClassicItem(XElement item)
        {
            string type = item.Name.LocalName;
            if (type.StartsWith("Hmi.Screen.", StringComparison.Ordinal)) type = type.Substring("Hmi.Screen.".Length);
            return J.Map("itemId", (string)item.Attribute("ID"), "type", type, "name", ClassicItemName(item),
                "texts", ClassicTexts(item, false), "properties", SimpleAttributes(item));
        }

        private class ClassicDoc
        {
            public XDocument Doc;
            public XElement Root;
            public string Path;
            public string WorkDir;
        }

        private static ClassicDoc ExportClassic(ScreenRef sr, string label)
        {
            string work = (string)TiaSession.NewWorkDir(label);
            string path = System.IO.Path.Combine(work, "screen.xml");
            MethodInfo mi = sr.Screen.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(ExportOptions) });
            if (mi == null) throw new BridgeException("HMI_EXPORT_UNSUPPORTED", "Classic Screen.Export method was not found.");
            mi.Invoke(sr.Screen, new object[] { new FileInfo(path), ExportOptions.WithDefaults });
            XDocument doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
            XElement root = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Hmi.Screen.Screen");
            if (root == null) throw new BridgeException("HMI_EXPORT_INVALID", "Exported classic screen XML does not contain Hmi.Screen.Screen.");
            return new ClassicDoc { Doc = doc, Root = root, Path = path, WorkDir = work };
        }

        private static object InspectClassic(TiaTarget target, ScreenRef sr)
        {
            ClassicDoc cd = ExportClassic(sr, "hmi-inspect");
            var items = new List<object>();
            foreach (XElement item in ClassicItems(cd.Root)) items.Add(DescribeClassicItem(item));
            return J.Map("target", J.Map("name", target.Name, "kind", "classic"), "screen", J.Map("name", sr.Name, "path", sr.Path),
                "screenProperties", SimpleAttributes(cd.Root), "itemCount", items.Count, "items", items,
                "note", "Classic screen is read through a TIA Openness XML export. Nothing was modified.");
        }

        private static string CultureDisplay(object mtItem)
        {
            object lang = TiaSession.GetProp(mtItem, "Language");
            if (lang != null)
            {
                object c = TiaSession.GetProp(lang, "Culture");
                if (c is CultureInfo) return ((CultureInfo)c).Name;
                if (c != null) return c.ToString();
                string ls = lang.ToString();
                if (!string.IsNullOrEmpty(ls)) return ls;
            }
            return "";
        }

        private static List<object> UnifiedTexts(object value)
        {
            var res = new List<object>();
            if (value == null) return res;
            object items = TiaSession.GetProp(value, "Items");
            if (items == null) return res;
            int n = TiaSession.CountProperty(items);
            for (int i = 0; i < n; i++)
            {
                object mi = TiaSession.ItemProperty(items, i);
                string raw = Convert.ToString(TiaSession.GetProp(mi, "Text"));
                res.Add(J.Map("culture", CultureDisplay(mi), "text", raw, "plainText", RichToPlain(raw)));
            }
            return res;
        }

        private static object FormatValue(object v)
        {
            if (v == null) return null;
            if (v is Color)
            {
                Color c = (Color)v;
                return c.A == 255 ? string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B) : string.Format("#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);
            }
            if (v is string || v is bool || v.GetType().IsEnum || v is int || v is long || v is uint || v is ulong || v is short || v is ushort || v is byte || v is sbyte || v is double || v is float || v is decimal) return v;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static bool IsScalar(object v)
        {
            if (v == null) return false;
            Type t = v.GetType();
            return v is string || v is bool || t.IsEnum || v is Color || v is int || v is long || v is uint || v is ulong || v is short || v is ushort || v is byte || v is sbyte || v is double || v is float || v is decimal;
        }

        private static Dictionary<string, object> UnifiedScalarProps(object obj)
        {
            var res = new Dictionary<string, object>();
            foreach (PropertyInfo p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length != 0 || !p.CanRead) continue;
                if (p.Name == "Parent") continue;
                object v;
                try { v = p.GetValue(obj, null); } catch { continue; }
                if (IsScalar(v)) res[p.Name] = FormatValue(v);
            }
            return res;
        }

        private static List<object> UnifiedTextProps(object obj)
        {
            var res = new List<object>();
            foreach (PropertyInfo p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length != 0 || !p.CanRead) continue;
                object v;
                try { v = p.GetValue(obj, null); } catch { continue; }
                if (v != null && v.GetType().Name == "MultilingualText")
                    res.Add(J.Map("property", p.Name, "cultures", UnifiedTexts(v)));
            }
            return res;
        }

        private static object DescribeUnifiedItem(object item, int index)
        {
            string name = Convert.ToString(TiaSession.GetProp(item, "Name"));
            return J.Map("itemIndex", index, "name", name, "type", item.GetType().Name, "typeFullName", item.GetType().FullName,
                "texts", UnifiedTextProps(item), "properties", UnifiedScalarProps(item));
        }

        private static object InspectUnified(TiaTarget target, ScreenRef sr)
        {
            object screen = sr.Screen;
            object comp = TiaSession.GetProp(screen, "ScreenItems");
            var items = new List<object>();
            if (comp != null)
            {
                int n = TiaSession.CountProperty(comp);
                for (int i = 0; i < n; i++) items.Add(DescribeUnifiedItem(TiaSession.ItemProperty(comp, i), i));
            }
            return J.Map("target", J.Map("name", target.Name, "kind", "unified"), "screen", J.Map("name", sr.Name, "path", sr.Path),
                "screenProperties", UnifiedScalarProps(screen), "itemCount", items.Count, "items", items,
                "note", "Unified screen items use itemIndex (0-based) or unique item name. Reflection API; nothing was modified.");
        }

        private static XElement FindClassicItem(XElement root, string itemId)
        {
            if (string.IsNullOrEmpty(itemId)) throw new BridgeException("ITEM_REQUIRED", "itemId is required. Read itemId from inspect.");
            List<XElement> items = ClassicItems(root);
            List<XElement> byId = items.Where(x => (string)x.Attribute("ID") == itemId).ToList();
            if (byId.Count == 1) return byId[0];
            List<XElement> byName = items.Where(x => TiaSession.Eq(ClassicItemName(x), itemId)).ToList();
            if (byName.Count == 1) return byName[0];
            if (byId.Count > 1 || byName.Count > 1) throw new BridgeException("ITEM_AMBIGUOUS", "itemId matches more than one item: " + itemId);
            throw new BridgeException("ITEM_NOT_FOUND", "Screen item not found: " + itemId);
        }

        private static object HandleClassicEdit(TiaTarget target, ScreenRef sr, string op, Dictionary<string, object> req)
        {
            if (op == "set_property") op = "set_item_property";
            ClassicDoc cd = ExportClassic(sr, "hmi-edit");
            object details;
            if (op == "set_item_text")
            {
                XElement item = FindClassicItem(cd.Root, J.Str(req, "itemId", ""));
                string compName = J.Str(req, "compositionName", "");
                List<XElement> texts = ClassicItemTexts(item).ToList();
                XElement mt = null;
                if (string.IsNullOrEmpty(compName))
                {
                    if (texts.Count != 1) throw new BridgeException("COMPOSITION_REQUIRED", "compositionName is required; this item has: " + string.Join(", ", texts.Select(t => (string)t.Attribute("CompositionName")).ToArray()));
                    mt = texts[0];
                }
                else mt = texts.FirstOrDefault(t => TiaSession.Eq((string)t.Attribute("CompositionName"), compName));
                if (mt == null) throw new BridgeException("TEXT_NOT_FOUND", "This item has no text composition '" + compName + "'. Available: " + string.Join(", ", texts.Select(t => (string)t.Attribute("CompositionName")).ToArray()));
                string culture = J.Str(req, "culture", "");
                var mis = mt.Descendants().Where(e => e.Name.LocalName == "MultilingualTextItem").ToList();
                XElement mi = string.IsNullOrEmpty(culture) ? mis.FirstOrDefault() : mis.FirstOrDefault(x => TiaSession.Eq(CultureOfClassicItem(x), culture));
                if (mi == null) throw new BridgeException("CULTURE_NOT_FOUND", "No text for culture '" + culture + "'. Available: " + string.Join(", ", mis.Select(CultureOfClassicItem).ToArray()));
                string newText = PlainInput(req);
                string oldText = ClassicTextValue(mi);
                XElement attrs = Child(mi, "AttributeList");
                if (attrs == null) { attrs = new XElement("AttributeList"); mi.AddFirst(attrs); }
                XElement textEl = Child(attrs, "Text");
                if (textEl == null) { textEl = new XElement("Text"); attrs.Add(textEl); }
                textEl.RemoveNodes();
                textEl.Add(new XElement("body", new XElement("p", newText)));
                details = J.Map("itemId", (string)item.Attribute("ID"), "property", (string)mt.Attribute("CompositionName"),
                    "culture", CultureOfClassicItem(mi), "from", oldText, "to", PlainToRich(newText),
                    "fromPlainText", RichToPlain(oldText), "toPlainText", newText, "changed", RichToPlain(oldText) != newText);
            }
            else if (op == "set_item_property")
            {
                XElement item = FindClassicItem(cd.Root, J.Str(req, "itemId", ""));
                details = SetXmlProperty(item, J.Str(req, "property", ""), J.Get(req, "value"));
            }
            else if (op == "set_screen_property")
            {
                details = SetXmlProperty(cd.Root, J.Str(req, "property", ""), J.Get(req, "value"));
            }
            else throw new BridgeException("UNKNOWN_OPERATION", "Unknown classic HMI operation: " + op + ". Supported: inspect, set_item_text, set_item_property, set_screen_property.");
            return ApplyClassic(target, sr, cd, op, details);
        }

        private static object SetXmlProperty(XElement elem, string property, object rawValue)
        {
            if (string.IsNullOrEmpty(property)) throw new BridgeException("PROPERTY_REQUIRED", "property is required");
            XElement attrs = Child(elem, "AttributeList");
            if (attrs == null) throw new BridgeException("PROPERTY_NOT_FOUND", "This object has no AttributeList.");
            XElement a = attrs.Elements().FirstOrDefault(e => TiaSession.Eq(e.Name.LocalName, property));
            if (a == null)
                throw new BridgeException("PROPERTY_NOT_FOUND", "Property '" + property + "' was not found. Simple properties: " + string.Join(", ", attrs.Elements().Where(e => !e.HasElements).Select(e => e.Name.LocalName).ToArray()));
            if (a.HasElements) throw new BridgeException("UNSUPPORTED_PROPERTY", "Property '" + property + "' is a structured value. Only leaf attributes are writable in the classic HMI editor.");
            string value = J.ScalarString(rawValue);
            if (value == null) throw new BridgeException("VALUE_REQUIRED", "value is required");
            string old = a.Value;
            a.SetValue(value);
            string id = (string)elem.Attribute("ID");
            return J.Map("itemId", id, "property", a.Name.LocalName, "from", old, "to", value, "changed", old != value);
        }

        private static void ImportClassic(object composition, string xmlPath)
        {
            MethodInfo mi = composition.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(ImportOptions) });
            if (mi == null) throw new BridgeException("HMI_IMPORT_UNSUPPORTED", "ScreenComposition.Import method was not found.");
            mi.Invoke(composition, new object[] { new FileInfo(xmlPath), ImportOptions.Override });
        }

        private static object ApplyClassic(TiaTarget target, ScreenRef sr, ClassicDoc cd, string op, object details)
        {
            string modifiedPath = System.IO.Path.Combine(cd.WorkDir, "modified.xml");
            cd.Doc.Save(modifiedPath, SaveOptions.DisableFormatting);
            string backup = System.IO.Path.Combine(TiaSession.DataDir, "backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + TiaSession.SafeFileName(sr.Name) + "-original.xml");
            int k = 1;
            while (File.Exists(backup)) backup = System.IO.Path.Combine(TiaSession.DataDir, "backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + TiaSession.SafeFileName(sr.Name) + "-original-" + (++k) + ".xml");
            File.Copy(cd.Path, backup, false);
            object baseline = TiaSession.Compile(target.Software, false);
            bool imported = false;
            try
            {
                ImportClassic(sr.Composition, modifiedPath);
                imported = true;
                object after = baseline == null ? null : TiaSession.Compile(target.Software, false);
                if (baseline != null && after != null)
                {
                    List<object> newErrors = TiaSession.NewErrors(baseline, after);
                    if (newErrors.Count > 0)
                    {
                        ImportClassic(sr.Composition, cd.Path);
                        imported = false;
                        object rollback = null;
                        try { rollback = TiaSession.Compile(target.Software, false); } catch (Exception rex) { rollback = J.Map("error", rex.Message); }
                        throw new BridgeException("COMPILE_REGRESSION", "The change introduced new HMI compile errors, so the original screen was re-imported and the change was rolled back.",
                            J.Map("rolledBack", true, "newErrors", newErrors, "baselineErrorCount", ((Dictionary<string, object>)baseline)["errorCount"],
                                "afterErrorCount", ((Dictionary<string, object>)after)["errorCount"], "rollbackCompile", rollback, "backup", backup));
                    }
                    TiaSession.Dirty = true;
                    return J.Map("applied", true, "operation", op, "details", details, "target", target.Name, "screen", sr.Name,
                        "verification", J.Map("state", ((Dictionary<string, object>)after)["state"], "errorCount", ((Dictionary<string, object>)after)["errorCount"],
                            "warningCount", ((Dictionary<string, object>)after)["warningCount"], "baselineErrorCount", ((Dictionary<string, object>)baseline)["errorCount"], "newErrorCount", 0,
                            "warnings", ((Dictionary<string, object>)after)["warnings"]),
                        "backup", backup, "modifiedXml", modifiedPath, "saved", false,
                        "note", "Modified in the open TIA project session. Call tia_project action=save to persist it to disk.");
                }
                TiaSession.Dirty = true;
                return J.Map("applied", true, "operation", op, "details", details, "target", target.Name, "screen", sr.Name,
                    "verification", J.Map("compileSkipped", true, "reason", "HMI target did not expose a compile provider"), "backup", backup, "modifiedXml", modifiedPath, "saved", false,
                    "note", "Modified in the open TIA project session. Call tia_project action=save to persist it to disk.");
            }
            catch (BridgeException) { throw; }
            catch (Exception ex)
            {
                Exception real = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                string note = "";
                if (imported)
                {
                    try { ImportClassic(sr.Composition, cd.Path); note = " Original screen XML was re-imported."; }
                    catch (Exception rex) { note = " ROLLBACK IMPORT FAILED: " + rex.Message + ". Original backup: " + backup; }
                }
                throw new BridgeException("HMI_IMPORT_FAILED", "Importing the modified screen failed: " + real.Message + note, real.ToString());
            }
        }

        private static object GetUnifiedScreenItem(object screen, Dictionary<string, object> req)
        {
            object comp = TiaSession.GetProp(screen, "ScreenItems");
            if (comp == null) throw new BridgeException("UNIFIED_ITEMS_UNAVAILABLE", "Screen has no ScreenItems composition.");
            int n = TiaSession.CountProperty(comp);
            int idx = J.Int(req, "itemIndex", -1);
            if (idx >= 0)
            {
                if (idx >= n) throw new BridgeException("ITEM_NOT_FOUND", "itemIndex " + idx + " is out of range; item count is " + n);
                return TiaSession.ItemProperty(comp, idx);
            }
            string name = J.Str(req, "item", "");
            if (string.IsNullOrEmpty(name)) throw new BridgeException("ITEM_REQUIRED", "item (Name or unique type) or itemIndex (0-based) is required for a Unified screen item.");
            var byName = new List<object>(); var byType = new List<object>();
            for (int i = 0; i < n; i++)
            {
                object it = TiaSession.ItemProperty(comp, i);
                string nm = Convert.ToString(TiaSession.GetProp(it, "Name"));
                string ty = it.GetType().Name;
                if (TiaSession.Eq(nm, name)) byName.Add(it);
                if (TiaSession.Eq(ty, name)) byType.Add(it);
            }
            if (byName.Count == 1) return byName[0];
            if (byName.Count > 1) throw new BridgeException("ITEM_AMBIGUOUS", "More than one item has Name '" + name + "'. Use itemIndex.");
            if (byType.Count == 1) return byType[0];
            if (byType.Count > 1) throw new BridgeException("ITEM_AMBIGUOUS", "More than one item has type '" + name + "'. Use item name or itemIndex.");
            throw new BridgeException("ITEM_NOT_FOUND", "No Unified item with name or type '" + name + "'; item count is " + n);
        }

        private static PropertyInfo FindPublicProp(object obj, string name)
        {
            if (string.IsNullOrEmpty(name)) throw new BridgeException("PROPERTY_REQUIRED", "property is required");
            PropertyInfo p = obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(x => TiaSession.Eq(x.Name, name) && x.GetIndexParameters().Length == 0);
            if (p == null) throw new BridgeException("PROPERTY_NOT_FOUND", "Property '" + name + "' was not found on " + obj.GetType().FullName);
            if (!p.CanRead || p.GetMethod == null || !p.GetMethod.IsPublic) throw new BridgeException("PROPERTY_READONLY", "Property '" + p.Name + "' is not readable.");
            return p;
        }

        private static PropertyInfo FindWritableProp(object obj, string name)
        {
            PropertyInfo p = FindPublicProp(obj, name);
            if (!p.CanWrite || p.SetMethod == null || !p.SetMethod.IsPublic) throw new BridgeException("PROPERTY_READONLY", "Property '" + p.Name + "' is read-only.");
            return p;
        }

        private static bool IsTextProp(PropertyInfo p)
        {
            return p.PropertyType.Name == "MultilingualText";
        }

        private static object ConvertPropValue(Type targetType, object raw)
        {
            if (targetType == typeof(string)) return J.ScalarString(raw);
            if (targetType == typeof(bool))
            {
                if (raw is bool) return raw;
                string s = (J.ScalarString(raw) ?? "").Trim().ToLowerInvariant();
                if (s == "true" || s == "1" || s == "yes") return true;
                if (s == "false" || s == "0" || s == "no") return false;
                throw new BridgeException("INVALID_VALUE", "Expected a boolean value (true/false).");
            }
            if (targetType.IsEnum)
            {
                if (raw != null && raw.GetType() == targetType) return raw;
                string s = J.ScalarString(raw);
                try { return Enum.Parse(targetType, s, true); }
                catch
                {
                    object num;
                    long lv;
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv)) { num = Enum.ToObject(targetType, lv); return num; }
                    throw new BridgeException("INVALID_VALUE", "Invalid value '" + s + "' for enum " + targetType.Name + ". Allowed: " + string.Join(", ", Enum.GetNames(targetType)));
                }
            }
            if (targetType.FullName == "System.Drawing.Color")
            {
                string s = (J.ScalarString(raw) ?? "").Trim();
                try
                {
                    if (s.StartsWith("#"))
                    {
                        string h = s.Substring(1);
                        if (h.Length == 6) return Color.FromArgb(255, int.Parse(h.Substring(0, 2), NumberStyles.HexNumber), int.Parse(h.Substring(2, 2), NumberStyles.HexNumber), int.Parse(h.Substring(4, 2), NumberStyles.HexNumber));
                        if (h.Length == 8) return Color.FromArgb(int.Parse(h.Substring(0, 2), NumberStyles.HexNumber), int.Parse(h.Substring(2, 2), NumberStyles.HexNumber), int.Parse(h.Substring(4, 2), NumberStyles.HexNumber), int.Parse(h.Substring(6, 2), NumberStyles.HexNumber));
                    }
                    if (s.IndexOf(',') >= 0)
                    {
                        string[] ps = s.Split(',');
                        if (ps.Length == 3) return Color.FromArgb(255, int.Parse(ps[0].Trim()), int.Parse(ps[1].Trim()), int.Parse(ps[2].Trim()));
                        if (ps.Length == 4) return Color.FromArgb(int.Parse(ps[0].Trim()), int.Parse(ps[1].Trim()), int.Parse(ps[2].Trim()), int.Parse(ps[3].Trim()));
                    }
                    Color named = Color.FromName(s);
                    if (named.IsKnownColor) return named;
                }
                catch { }
                throw new BridgeException("INVALID_VALUE", "Invalid color '" + s + "'. Use #RRGGBB, #AARRGGBB or R,G,B.");
            }
            if (targetType == typeof(uint))
            {
                if (raw is uint) return raw;
                string s = J.ScalarString(raw);
                uint u;
                if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out u)) return u;
                throw new BridgeException("INVALID_VALUE", "Expected an unsigned integer; got '" + s + "'.");
            }
            try { return Convert.ChangeType(raw, targetType, CultureInfo.InvariantCulture); }
            catch { throw new BridgeException("INVALID_VALUE", "Cannot convert '" + J.ScalarString(raw) + "' to " + targetType.Name + "."); }
        }

        private static object HandleUnifiedEdit(TiaTarget target, ScreenRef sr, string op, Dictionary<string, object> req)
        {
            if (op == "set_property") op = "set_item_property";
            object baseline = TiaSession.Compile(target.Software, false);
            var undo = new List<Action>();
            object details;
            try
            {
                if (op == "set_item_text")
                {
                    object item = GetUnifiedScreenItem(sr.Screen, req);
                    string propName = J.Str(req, "property", "Text");
                    // TIA exposes RichText properties as read-only MultilingualText
                    // containers; the contained text items are still writable.
                    PropertyInfo p = FindPublicProp(item, propName);
                    if (!IsTextProp(p)) throw new BridgeException("NOT_TEXT_PROPERTY", "Property '" + p.Name + "' is not a MultilingualText. Use set_item_property for scalar properties.");
                    object mt = p.GetValue(item, null);
                    string culture = J.Str(req, "culture", "");
                    object items = TiaSession.GetProp(mt, "Items");
                    int n = TiaSession.CountProperty(items);
                    object chosen = null; string chosenCulture = "";
                    for (int i = 0; i < n; i++)
                    {
                        object mi = TiaSession.ItemProperty(items, i);
                        string c = CultureDisplay(mi);
                        if (string.IsNullOrEmpty(culture) && chosen == null) { chosen = mi; chosenCulture = c; }
                        if (!string.IsNullOrEmpty(culture) && TiaSession.Eq(c, culture)) { chosen = mi; chosenCulture = c; break; }
                    }
                    if (chosen == null)
                    {
                        var avail = new List<string>();
                        for (int i = 0; i < n; i++) avail.Add(CultureDisplay(TiaSession.ItemProperty(items, i)));
                        throw new BridgeException("CULTURE_NOT_FOUND", "No text for culture '" + culture + "'. Available: " + string.Join(", ", avail.ToArray()));
                    }
                    PropertyInfo textProp = chosen.GetType().GetProperty("Text");
                    string oldText = Convert.ToString(textProp.GetValue(chosen, null));
                    string newText = RichInput(req);
                    object chosenRef = chosen;
                    undo.Add(delegate { textProp.SetValue(chosenRef, oldText, null); });
                    textProp.SetValue(chosen, newText, null);
                    details = J.Map("item", Convert.ToString(TiaSession.GetProp(item, "Name")), "property", p.Name, "culture", chosenCulture,
                        "from", oldText, "to", newText, "fromPlainText", RichToPlain(oldText), "toPlainText", RichToPlain(newText), "changed", oldText != newText);
                }
                else if (op == "set_item_property")
                {
                    object item = GetUnifiedScreenItem(sr.Screen, req);
                    details = SetReflectionProperty(item, undo, J.Str(req, "property", ""), J.Get(req, "value"));
                }
                else if (op == "set_screen_property")
                {
                    details = SetReflectionProperty(sr.Screen, undo, J.Str(req, "property", ""), J.Get(req, "value"));
                }
                else throw new BridgeException("UNKNOWN_OPERATION", "Unknown Unified HMI operation: " + op + ". Supported: inspect, set_item_text, set_item_property, set_screen_property.");
            }
            catch (Exception ex)
            {
                RunUndo(undo);
                if (ex is BridgeException) throw;
                throw new BridgeException("HMI_EDIT_FAILED", "Unified HMI edit failed: " + ex.Message, ex.ToString());
            }
            object after = null;
            try { after = baseline == null ? null : TiaSession.Compile(target.Software, false); }
            catch (Exception ex)
            {
                RunUndo(undo);
                try { TiaSession.Compile(target.Software, false); } catch { }
                throw new BridgeException("HMI_COMPILE_FAILED", "Compilation after the Unified edit failed; the property change was restored: " + ex.Message, ex.ToString());
            }
            if (baseline != null && after != null)
            {
                List<object> newErrors = TiaSession.NewErrors(baseline, after);
                if (newErrors.Count > 0)
                {
                    RunUndo(undo);
                    object rollback = null;
                    try { rollback = TiaSession.Compile(target.Software, false); } catch (Exception rex) { rollback = J.Map("error", rex.Message); }
                    throw new BridgeException("COMPILE_REGRESSION", "The change introduced new HMI compile errors, so the property change was restored.",
                        J.Map("rolledBack", true, "newErrors", newErrors, "baselineErrorCount", ((Dictionary<string, object>)baseline)["errorCount"],
                            "afterErrorCount", ((Dictionary<string, object>)after)["errorCount"], "rollbackCompile", rollback));
                }
                TiaSession.Dirty = true;
                return J.Map("applied", true, "operation", op, "details", details, "target", target.Name, "screen", sr.Name,
                    "verification", J.Map("state", ((Dictionary<string, object>)after)["state"], "errorCount", ((Dictionary<string, object>)after)["errorCount"],
                        "warningCount", ((Dictionary<string, object>)after)["warningCount"], "baselineErrorCount", ((Dictionary<string, object>)baseline)["errorCount"], "newErrorCount", 0,
                        "warnings", ((Dictionary<string, object>)after)["warnings"]), "saved", false,
                    "note", "Modified in the open TIA project session. Call tia_project action=save to persist it to disk.");
            }
            TiaSession.Dirty = true;
            return J.Map("applied", true, "operation", op, "details", details, "target", target.Name, "screen", sr.Name,
                "verification", J.Map("compileSkipped", true, "reason", "HMI target did not expose a compile provider"), "saved", false,
                "note", "Modified in the open TIA project session. Call tia_project action=save to persist it to disk.");
        }

        private static object SetReflectionProperty(object obj, List<Action> undo, string name, object raw)
        {
            if (raw == null) throw new BridgeException("VALUE_REQUIRED", "value is required");
            PropertyInfo p = FindWritableProp(obj, name);
            if (IsTextProp(p)) throw new BridgeException("NOT_SCALAR_PROPERTY", "Property '" + p.Name + "' is MultilingualText; use set_item_text.");
            Type t = p.PropertyType;
            Type underlying = Nullable.GetUnderlyingType(t) ?? t;
            if (!(underlying == typeof(string) || underlying == typeof(bool) || underlying.IsEnum || underlying.FullName == "System.Drawing.Color" ||
                underlying == typeof(int) || underlying == typeof(uint) || underlying == typeof(long) || underlying == typeof(ulong) || underlying == typeof(short) || underlying == typeof(ushort) || underlying == typeof(byte) || underlying == typeof(sbyte) ||
                underlying == typeof(double) || underlying == typeof(float) || underlying == typeof(decimal)))
                throw new BridgeException("UNSUPPORTED_PROPERTY", "Property '" + p.Name + "' has structured type " + t.FullName + "; only scalar, enum and Color properties are writable.");
            object converted = ConvertPropValue(underlying, raw);
            object old = p.GetValue(obj, null);
            object objRef = obj;
            PropertyInfo pRef = p;
            undo.Add(delegate { pRef.SetValue(objRef, old, null); });
            p.SetValue(obj, converted, null);
            return J.Map("item", Convert.ToString(TiaSession.GetProp(obj, "Name")), "property", p.Name, "from", FormatValue(old), "to", FormatValue(converted), "changed", !object.Equals(old, converted));
        }

        private static void RunUndo(List<Action> undo)
        {
            for (int i = undo.Count - 1; i >= 0; i--)
            {
                try { undo[i](); } catch { }
            }
        }
    }
}
