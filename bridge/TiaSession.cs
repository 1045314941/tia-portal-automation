using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;

namespace DshTia
{
    public class TiaTarget
    {
        public string Kind;
        public string Name;
        public string Device;
        public string DeviceItem;
        public object Software;
        public override string ToString() { return Kind + ":" + Name; }
    }

    public class PlcBlockRef
    {
        public PlcBlock Block;
        public PlcBlockGroup Group;
        public string GroupPath;
        public string Path;
        public string Name;
    }

    public static class TiaSession
    {
        public static TiaPortal Portal;
        public static Project Project;
        public static string ProjectPath;
        public static bool Dirty;
        public static string DataDir;

        public static void Initialize(string dataDir) { DataDir = dataDir; }
        public static bool Connected { get { return Portal != null; } }

        public static void EnsurePortal()
        {
            if (Portal != null) return;
            try { Portal = new TiaPortal(TiaPortalMode.WithoutUserInterface); }
            catch (Exception ex)
            {
                Program.Log("TIA CONNECT FAILED " + ex.GetType().FullName + " " + ex.Message);
                throw new BridgeException("TIA_CONNECT_FAILED", "Could not connect to TIA Portal: " + ex.Message, ex.ToString());
            }
        }

        public static void Dispose()
        {
            try { if (Project != null) { Project.Close(); } } catch { }
            try { if (Portal != null) Portal.Dispose(); } catch { }
            Project = null; ProjectPath = null; Dirty = false; Portal = null;
        }

        public static void RequireProject()
        {
            if (Project == null) throw new BridgeException("NO_PROJECT", "No project is open. Call tia_project action=open first.");
        }

        public static object Status()
        {
            var d = J.Map("version", Program.Version, "dataDir", DataDir, "connected", Connected, "projectOpen", Project != null);
            if (Project != null)
                d["project"] = J.Map("name", Project.Name, "path", ProjectPath, "modified", Dirty || Project.IsModified);
            return d;
        }

        public static string ExpandPath(string input)
        {
            if (string.IsNullOrEmpty(input)) throw new BridgeException("INVALID_PATH", "Project path is required");
            string p = input.Trim().Trim('"');
            p = Environment.ExpandEnvironmentVariables(p);
            return Path.GetFullPath(p);
        }

        public static object Open(string path, bool saveOnClose)
        {
            string full = ExpandPath(path);
            if (Project != null)
            {
                if (string.Equals(ProjectPath, full, StringComparison.OrdinalIgnoreCase))
                    return Overview();
                throw new BridgeException("PROJECT_ALREADY_OPEN", "Another project is already open in the bridge: " + ProjectPath + ". Call tia_project action=close first.");
            }
            if (!File.Exists(full)) throw new BridgeException("PROJECT_NOT_FOUND", "Project file not found: " + full);
            EnsurePortal();
            try
            {
                Project = Portal.Projects.Open(new FileInfo(full));
                ProjectPath = full;
                Dirty = false;
                Program.Log("OPENED " + ProjectPath + " name=" + Project.Name);
                return Overview();
            }
            catch (Exception ex)
            {
                Project = null; ProjectPath = null;
                throw new BridgeException("PROJECT_OPEN_FAILED", "Failed to open project: " + ex.Message, ex.ToString());
            }
        }

        public static object Close(bool save)
        {
            if (Project == null) return J.Map("closed", false);
            string name = Project.Name;
            if (save)
            {
                Project.Save();
            }
            Project.Close();
            Program.Log("CLOSED " + name + " save=" + save);
            Project = null; ProjectPath = null; Dirty = false;
            return J.Map("closed", true, "saved", save, "name", name);
        }

        public static object Save()
        {
            RequireProject();
            Project.Save();
            Dirty = false;
            return J.Map("saved", true, "path", ProjectPath);
        }

        public static List<TiaTarget> Targets()
        {
            RequireProject();
            var list = new List<TiaTarget>();
            // Several device items can expose the same software through different
            // COM wrappers (and Project.Devices may return equivalent wrappers).
            // Reference identity is therefore not a reliable de-duplication key.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Device device in Project.Devices)
            {
                foreach (DeviceItem item in FlattenDeviceItems(device.DeviceItems))
                {
                    SoftwareContainer sc = null;
                    try { sc = item.GetService<SoftwareContainer>(); } catch { }
                    if (sc == null || sc.Software == null) continue;
                    object software = sc.Software;
                    string tn = software.GetType().FullName ?? "";
                    string kind = null;
                    if (software is PlcSoftware || tn == "Siemens.Engineering.SW.PlcSoftware") kind = "plc";
                    else if (tn.StartsWith("Siemens.Engineering.HmiUnified.", StringComparison.Ordinal)) kind = "hmi-unified";
                    else if (tn.StartsWith("Siemens.Engineering.Hmi.", StringComparison.Ordinal) && !tn.Contains(".Screen.")) kind = "hmi-classic";
                    if (kind == null) continue;
                    string swName = null;
                    try { swName = Convert.ToString(GetProp(software, "Name")); } catch { }
                    string dedupeKey = kind + "|" + device.Name + "|" + (swName ?? "");
                    if (!seen.Add(dedupeKey)) continue;
                    list.Add(new TiaTarget { Kind = kind, Name = string.IsNullOrEmpty(swName) ? item.Name : swName, Device = device.Name, DeviceItem = item.Name, Software = software });
                }
            }
            return list;
        }

        private static IEnumerable<DeviceItem> FlattenDeviceItems(IEnumerable<DeviceItem> src)
        {
            foreach (DeviceItem d in src)
            {
                yield return d;
                foreach (DeviceItem c in FlattenDeviceItems(d.Items)) yield return c;
            }
        }

        public static TiaTarget ResolvePlc(string selector)
        {
            var all = Targets().Where(t => t.Kind == "plc").ToList();
            if (string.IsNullOrEmpty(selector))
            {
                if (all.Count == 1) return all[0];
                throw new BridgeException("PLC_REQUIRED", "Specify plc. Available PLCs: " + string.Join(", ", all.Select(x => x.Name).ToArray()));
            }
            var m = all.Where(t => Eq(t.Name, selector) || Eq(t.Device, selector) || Eq(t.DeviceItem, selector)).ToList();
            if (m.Count == 1) return m[0];
            if (m.Count > 1) throw new BridgeException("PLC_AMBIGUOUS", "PLC selector matches multiple software targets: " + string.Join(", ", m.Select(x => x.Name).ToArray()));
            throw new BridgeException("PLC_NOT_FOUND", "PLC not found: " + selector + ". Available: " + string.Join(", ", all.Select(x => x.Name).ToArray()));
        }

        public static TiaTarget ResolveHmi(string selector)
        {
            var all = Targets().Where(t => t.Kind.StartsWith("hmi-", StringComparison.Ordinal)).ToList();
            if (string.IsNullOrEmpty(selector))
            {
                if (all.Count == 1) return all[0];
                throw new BridgeException("HMI_REQUIRED", "Specify target. Available HMIs: " + string.Join(", ", all.Select(x => x.Name + " [" + x.Kind + "]").ToArray()));
            }
            var m = all.Where(t => Eq(t.Name, selector) || Eq(t.Device, selector) || Eq(t.DeviceItem, selector) || Eq(t.Kind, selector)).ToList();
            if (m.Count == 1) return m[0];
            if (m.Count > 1) throw new BridgeException("HMI_AMBIGUOUS", "target matches multiple HMI software targets: " + string.Join(", ", m.Select(x => x.Name + " [" + x.Kind + "]").ToArray()));
            throw new BridgeException("HMI_NOT_FOUND", "HMI not found: " + selector + ". Available: " + string.Join(", ", all.Select(x => x.Name + " [" + x.Kind + "]").ToArray()));
        }

        public static object Overview()
        {
            RequireProject();
            var plcs = new List<object>();
            var hmis = new List<object>();
            foreach (TiaTarget t in Targets())
            {
                if (t.Kind == "plc")
                {
                    var blocks = new List<object>();
                    PlcSoftware sw = (PlcSoftware)t.Software;
                    WalkBlocks(sw.BlockGroup, "", blocks);
                    plcs.Add(J.Map("name", t.Name, "device", t.Device, "blocks", blocks));
                }
                else
                {
                    var screens = new List<object>();
                    foreach (object s in HmiEditor.GetScreens(t))
                    {
                        var m = J.Map("name", Convert.ToString(GetProp(s, "Name")));
                        object w = GetProp(s, "Width"); object h = GetProp(s, "Height");
                        if (w != null) m["width"] = w;
                        if (h != null) m["height"] = h;
                        screens.Add(m);
                    }
                    hmis.Add(J.Map("kind", t.Kind == "hmi-classic" ? "classic" : "unified", "name", t.Name, "device", t.Device, "screens", screens));
                }
            }
            var proj = J.Map("name", Project.Name, "path", ProjectPath, "modified", Dirty || Project.IsModified);
            int blockCount = 0;
            foreach (object p in plcs) blockCount += ((IList)((Dictionary<string, object>)p)["blocks"]).Count;
            return J.Map("project", proj, "plcs", plcs, "hmis", hmis, "summary", J.Map(
                "plcCount", plcs.Count, "hmiCount", hmis.Count, "blockCount", blockCount));
        }

        private static void WalkBlocks(PlcBlockGroup group, string prefix, List<object> list)
        {
            string basePath = string.IsNullOrEmpty(prefix) ? "" : prefix + "/";
            foreach (PlcBlock b in group.Blocks)
            {
                var m = J.Map("name", b.Name, "path", basePath + b.Name);
                try { m["number"] = b.Number; } catch { }
                try { m["language"] = b.ProgrammingLanguage.ToString(); } catch { }
                list.Add(m);
            }
            foreach (PlcBlockGroup g in group.Groups)
                WalkBlocks(g, basePath + g.Name, list);
        }

        public static PlcBlockRef FindPlcBlock(PlcSoftware plc, string selector)
        {
            if (string.IsNullOrEmpty(selector)) throw new BridgeException("BLOCK_REQUIRED", "block is required");
            string normalized = selector.Replace('\\', '/').Trim('/');
            var all = new List<PlcBlockRef>();
            CollectBlocks(plc.BlockGroup, "", all);
            var exactPath = all.Where(b => Eq(b.Path, normalized)).ToList();
            if (exactPath.Count == 1) return exactPath[0];
            var byName = all.Where(b => Eq(b.Name, normalized)).ToList();
            if (byName.Count == 1) return byName[0];
            if (byName.Count > 1) throw new BridgeException("BLOCK_AMBIGUOUS", "block name exists in several groups; use its path: " + string.Join(", ", byName.Select(b => b.Path).ToArray()));
            throw new BridgeException("BLOCK_NOT_FOUND", "PLC block not found: " + selector);
        }

        private static void CollectBlocks(PlcBlockGroup group, string prefix, List<PlcBlockRef> list)
        {
            string basePath = string.IsNullOrEmpty(prefix) ? "" : prefix + "/";
            foreach (PlcBlock b in group.Blocks)
                list.Add(new PlcBlockRef { Block = b, Group = group, GroupPath = prefix, Name = b.Name, Path = basePath + b.Name });
            foreach (PlcBlockGroup g in group.Groups)
                CollectBlocks(g, basePath + g.Name, list);
        }

        public static string SafeFileName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            return sb.ToString();
        }

        public static object NewWorkDir(string prefix)
        {
            string d = Path.Combine(DataDir, "work", prefix + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            return d;
        }

        public static object GetCompileProvider(object software)
        {
            object provider = software as ICompilable;
            if (provider == null)
            {
                try
                {
                    var gs = software.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == "GetService" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).FirstOrDefault();
                    if (gs != null) provider = gs.MakeGenericMethod(typeof(ICompilable)).Invoke(software, null);
                }
                catch { }
            }
            if (provider == null)
            {
                try
                {
                    var gs = software.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == "GetService" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).FirstOrDefault();
                    Type cpType = typeof(PlcSoftware).Assembly.GetType("Siemens.Engineering.Compiler.CompileProvider");
                    if (gs != null && cpType != null) provider = gs.MakeGenericMethod(cpType).Invoke(software, null);
                }
                catch { }
            }
            return provider;
        }

        public static object Compile(object software, bool required = true)
        {
            object provider = GetCompileProvider(software);
            if (provider == null)
            {
                if (required) throw new BridgeException("COMPILE_UNSUPPORTED", "The target does not expose Siemens compile support.");
                return null;
            }
            var mi = provider.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(m => m.Name == "Compile" && m.GetParameters().Length == 0 && m.ReturnType == typeof(CompilerResult));
            if (mi == null && provider is ICompilable) mi = typeof(ICompilable).GetMethod("Compile");
            if (mi == null) throw new BridgeException("COMPILE_UNSUPPORTED", "Compile method was not found on " + provider.GetType().FullName);
            CompilerResult result = (CompilerResult)mi.Invoke(provider, null);
            int errorCount = result.ErrorCount;
            int warningCount = result.WarningCount;
            var errors = new List<object>();
            var warnings = new List<object>();
            CollectCompilerMessages(result.Messages, errors, warnings, 0);
            return J.Map("state", result.State.ToString(), "errorCount", errorCount, "warningCount", warningCount,
                "errors", errors, "warnings", warnings.Take(50).ToList(), "warningsTruncated", warnings.Count > 50);
        }

        private static void CollectCompilerMessages(IEnumerable<CompilerResultMessage> messages,
            List<object> errors, List<object> warnings, int depth)
        {
            // TIA Portal returns the useful diagnostic text in child CompilerResultMessage
            // collections (often several levels down). Enumerating only result.Messages
            // reports errorCount > 0 with an empty errors array and breaks rollback checks.
            if (messages == null || depth > 12) return;
            foreach (CompilerResultMessage msg in messages)
            {
                string state = "";
                try { state = msg.State.ToString(); } catch { }
                if (state.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals("Warning", StringComparison.OrdinalIgnoreCase))
                {
                    string path = "";
                    try { path = msg.Path ?? ""; } catch { }
                    string desc = "";
                    try { desc = msg.Description ?? ""; } catch { }
                    // TIA also marks the hierarchy nodes (PLC / group / block) with
                    // State=Error and appends a synthetic "Compiling finished" line.
                    // Only leaf messages with actual text are useful diagnostics;
                    // counting the ancestors here makes one real error look like 5+.
                    if (!string.IsNullOrWhiteSpace(desc) &&
                        !desc.StartsWith("Compiling finished", StringComparison.OrdinalIgnoreCase))
                    {
                        var item = J.Map("state", state, "path", path, "description", desc);
                        if (state.Equals("Error", StringComparison.OrdinalIgnoreCase)) errors.Add(item);
                        else warnings.Add(item);
                    }
                }
                try { CollectCompilerMessages(msg.Messages, errors, warnings, depth + 1); } catch { }
            }
        }

        public static Dictionary<string, string> ErrorKeys(object compileSummary)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var d = (Dictionary<string, object>)compileSummary;
            foreach (object o in (IEnumerable)d["errors"])
            {
                var m = (Dictionary<string, object>)o;
                string key = J.Str(m, "path") + "|" + J.Str(m, "description");
                result[key] = key;
            }
            return result;
        }

        public static List<object> NewErrors(object baseline, object after)
        {
            var before = ErrorKeys(baseline);
            var res = new List<object>();
            var d = (Dictionary<string, object>)after;
            foreach (object o in (IEnumerable)d["errors"])
            {
                var m = (Dictionary<string, object>)o;
                string key = J.Str(m, "path") + "|" + J.Str(m, "description");
                if (!before.ContainsKey(key)) res.Add(o);
            }
            return res;
        }

        public static bool Eq(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }

        public static object GetProp(object target, string name)
        {
            if (target == null) return null;
            var pi = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (pi == null) return null;
            return pi.GetValue(target, null);
        }

        public static int CountProperty(object o)
        {
            return Convert.ToInt32(GetProp(o, "Count"));
        }

        public static object ItemProperty(object o, int i)
        {
            var pi = o.GetType().GetProperty("Item", BindingFlags.Public | BindingFlags.Instance);
            if (pi == null) throw new InvalidOperationException("No Item indexer on " + o.GetType().FullName);
            return pi.GetValue(o, new object[] { i });
        }
    }

    public class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Default = new ReferenceEqualityComparer<T>();
        public bool Equals(T x, T y) { return object.ReferenceEquals(x, y); }
        public int GetHashCode(T obj) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj); }
    }
}
