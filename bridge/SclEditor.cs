using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;

namespace DshTia
{
    /// <summary>
    /// High-level authoring for FC/FB/global-DB blocks through a TIA Portal external
    /// SCL source. Organization blocks are deliberately excluded: the user requires
    /// Main and other OBs to stay in Ladder (LAD). New/replaced blocks are compiled
    /// and transactionally rolled back if generating them fails or adds compile errors.
    /// </summary>
    public static class SclEditor
    {
        public static object Handle(Dictionary<string, object> req)
        {
            TiaSession.RequireProject();
            TiaTarget target = TiaSession.ResolvePlc(J.Str(req, "plc", ""));
            string op = J.Str(req, "op", "").ToLowerInvariant();
            if (op == "import") return Import(target, req);
            throw new BridgeException("UNKNOWN_SCL_OP", "Unknown SCL operation: " + op + ". Supported: import.");
        }

        private static List<string> StringList(object value)
        {
            var result = new List<string>();
            var enumerable = value as IEnumerable;
            if (enumerable == null || value is string) return result;
            foreach (object item in enumerable)
            {
                string s = Convert.ToString(item);
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s.Trim());
            }
            return result;
        }

        private static bool Contains(List<string> names, string name)
        {
            return names.Any(x => TiaSession.Eq(x, name));
        }

        private static Dictionary<string, PlcBlock> RootBlocks(PlcSoftware plc)
        {
            var map = new Dictionary<string, PlcBlock>(StringComparer.OrdinalIgnoreCase);
            foreach (PlcBlock block in plc.BlockGroup.Blocks) map[block.Name] = block;
            return map;
        }

        private static Dictionary<string, object> DescribeBlock(PlcBlock block, bool existed)
        {
            var d = J.Map("name", block.Name, "existed", existed);
            try { d["type"] = block.GetType().Name; } catch { }
            try { d["number"] = block.Number; } catch { }
            try { d["language"] = block.ProgrammingLanguage.ToString(); } catch { }
            try { d["consistent"] = block.IsConsistent; } catch { }
            return d;
        }

        private static List<List<string>> ParseBlockDeclarations(string code)
        {
            const string pattern = @"(?im)^[ \t]*(FUNCTION_BLOCK|FUNCTION|DATA_BLOCK|ORGANIZATION_BLOCK)[ \t]+(?:""([^""]+)""|([A-Za-z_][A-Za-z0-9_]*))";
            var declarations = new List<List<string>>();
            foreach (Match match in Regex.Matches(code, pattern))
            {
                string kind = match.Groups[1].Value.ToUpperInvariant();
                string name = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                declarations.Add(new List<string> { kind, name });
            }
            return declarations;
        }

        private static object Import(TiaTarget target, Dictionary<string, object> req)
        {
            PlcSoftware plc = (PlcSoftware)target.Software;
            string code = J.Str(req, "code", "");
            string sourceFile = J.Str(req, "sourceFile", "");
            string inputSource = "inline code";
            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(sourceFile))
            {
                string full = TiaSession.ExpandPath(sourceFile);
                if (!File.Exists(full)) throw new BridgeException("SCL_FILE_NOT_FOUND", "SCL source file was not found: " + full);
                code = File.ReadAllText(full, Encoding.UTF8);
                inputSource = full;
            }
            if (string.IsNullOrWhiteSpace(code))
                throw new BridgeException("SCL_EMPTY", "Pass non-empty code or sourceFile containing a complete SCL FC/FB/global DB source.");

            List<List<string>> declarations = ParseBlockDeclarations(code);
            if (declarations.Count == 0)
                throw new BridgeException("SCL_NO_BLOCKS", "No top-level FUNCTION, FUNCTION_BLOCK, DATA_BLOCK or ORGANIZATION_BLOCK declaration was found in the SCL source.");
            if (declarations.Any(d => d[0] == "ORGANIZATION_BLOCK"))
                throw new BridgeException("SCL_OB_UNSUPPORTED", "SCL import does not create/replace organization blocks. Main and other OBs must remain Ladder (LAD); use tia_ladder to inspect or edit the OB.");

            List<string> declaredNames = declarations.Select(d => d[1]).ToList();
            Dictionary<string, PlcBlock> before = RootBlocks(plc);
            List<string> replace = StringList(J.Get(req, "replace"));
            foreach (string name in declaredNames)
            {
                if (before.ContainsKey(name) && !Contains(replace, name))
                    throw new BridgeException("SCL_BLOCK_EXISTS", "Block '" + name + "' already exists. Add its exact name to replace after backing up/gaining approval, or choose another block name.");
            }
            foreach (string name in replace)
            {
                if (!before.ContainsKey(name))
                    throw new BridgeException("SCL_REPLACE_NOT_FOUND", "Block listed in replace was not found at the PLC root: " + name);
                if (!Contains(declaredNames, name))
                    throw new BridgeException("SCL_REPLACE_NOT_DECLARED", "replace includes '" + name + "', but the SCL source does not declare a block with that name. Refusing to delete it without a replacement.");
            }

            string sourceName = J.Str(req, "sourceName", "");
            var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PlcExternalSource existing in plc.ExternalSourceGroup.ExternalSources) sourceNames.Add(existing.Name);
            if (string.IsNullOrWhiteSpace(sourceName))
                sourceName = "DshScl_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            if (!sourceName.All(c => char.IsLetterOrDigit(c) || c == '_'))
                throw new BridgeException("SCL_SOURCE_NAME", "sourceName may contain only ASCII letters, digits and underscore.");
            if (sourceNames.Contains(sourceName))
                throw new BridgeException("SCL_SOURCE_NAME_EXISTS", "An external source named '" + sourceName + "' already exists; omit sourceName to auto-generate a unique one.");

            string backupDir = Path.Combine(TiaSession.DataDir, "backups", "scl-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            var backups = new List<Dictionary<string, object>>();
            var deleted = new List<string>();
            bool mutated = false;
            Dictionary<string, object> baseline = null;
            string workDir = (string)TiaSession.NewWorkDir("scl-" + TiaSession.SafeFileName(sourceName));
            string sourcePath = Path.Combine(workDir, "source.scl");

            // Preflight backup before deleting anything.
            try
            {
                baseline = (Dictionary<string, object>)TiaSession.Compile(plc, true);
                foreach (string name in replace)
                {
                    Directory.CreateDirectory(backupDir);
                    string exportPath = Path.Combine(backupDir, TiaSession.SafeFileName(name) + ".xml");
                    before[name].Export(new FileInfo(exportPath), ExportOptions.WithDefaults);
                    backups.Add(J.Map("name", before[name].Name, "export", exportPath));
                }
            }
            catch (Exception ex)
            {
                throw new BridgeException("SCL_PREFLIGHT_FAILED", "Could not compile/export existing blocks before the SCL import; nothing was changed. " + ex.Message, ex.ToString());
            }

            File.WriteAllText(sourcePath, code, new UTF8Encoding(true));
            Program.Log("SCL IMPORT source=" + sourceName + " path=" + workDir + " replace=" + string.Join(",", replace.ToArray()) + " input=" + inputSource);
            PlcExternalSource source = null;
            var generated = new List<object>();
            Dictionary<string, object> afterCompile = null;
            List<object> newErrors = null;
            try
            {
                foreach (Dictionary<string, object> backup in backups)
                {
                    string name = J.Str(backup, "name");
                    before[name].Delete();
                    deleted.Add(name);
                    mutated = true;
                }
                source = plc.ExternalSourceGroup.ExternalSources.CreateFromFile(sourceName, sourcePath);
                IList<IEngineeringObject> created = source.GenerateBlocksFromSource(GenerateBlockOption.None);
                if (created != null)
                {
                    foreach (object item in created)
                    {
                        var m = J.Map("objectType", item == null ? "" : item.GetType().Name);
                        object name = TiaSession.GetProp(item, "Name");
                        if (name != null) m["name"] = Convert.ToString(name);
                        generated.Add(m);
                    }
                }
                afterCompile = (Dictionary<string, object>)TiaSession.Compile(plc, true);
                newErrors = TiaSession.NewErrors(baseline, afterCompile);
            }
            catch (Exception ex)
            {
                object rollback = mutated ? Rollback(plc, before, deleted, backups, baseline) : null;
                throw new BridgeException("SCL_IMPORT_FAILED", "TIA Portal rejected the SCL source or importing it failed; " +
                    (mutated ? "the original blocks were restored in memory (see rolledBack/rollback). " : "nothing had been changed. ") + ex.Message,
                    J.Map("rolledBack", mutated, "rollback", rollback, "exception", ex.ToString(), "sourcePath", sourcePath));
            }
            finally
            {
                if (source != null)
                {
                    try { source.Delete(); }
                    catch (Exception ex) { Program.Log("SCL SOURCE CLEANUP WARNING " + ex.Message); }
                }
            }

            if (newErrors.Count > 0)
            {
                object rollback = Rollback(plc, before, deleted, backups, baseline);
                throw new BridgeException("COMPILE_REGRESSION", "The SCL import introduced " + newErrors.Count + " new compile error(s); the original blocks were restored in memory. Fix the diagnostics and retry.",
                    J.Map("rolledBack", true, "rollback", rollback, "newErrors", newErrors, "baselineErrorCount", baseline["errorCount"],
                        "afterErrorCount", afterCompile["errorCount"], "sourcePath", sourcePath));
            }

            Dictionary<string, PlcBlock> after = RootBlocks(plc);
            var changed = new List<object>();
            foreach (PlcBlock block in after.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
                if (!before.ContainsKey(block.Name) || Contains(deleted, block.Name)) changed.Add(DescribeBlock(block, false));
            var missing = declaredNames.Where(n => !after.ContainsKey(n)).ToList();
            if (missing.Count > 0)
            {
                object rollback = Rollback(plc, before, deleted, backups, baseline);
                throw new BridgeException("SCL_BLOCKS_MISSING", "TIA Portal returned without generating the declared block(s): " + string.Join(", ", missing.ToArray()) + ". The import was rolled back.",
                    J.Map("rolledBack", true, "rollback", rollback, "missing", missing, "sourcePath", sourcePath));
            }

            TiaSession.Dirty = true;
            return J.Map("imported", true, "plc", target.Name, "sourceName", sourceName, "sourcePath", sourcePath, "inputSource", inputSource,
                "replaced", deleted, "backups", backups, "generated", generated, "changedBlocks", changed,
                "verification", J.Map("state", afterCompile["state"], "errorCount", afterCompile["errorCount"], "warningCount", afterCompile["warningCount"],
                    "baselineErrorCount", baseline["errorCount"], "newErrorCount", 0, "warnings", afterCompile["warnings"]),
                "saved", false, "note", "SCL source was compiled and its generated FC/FB/global DB blocks are in the open project session. Call tia_project action=save to persist. Organization blocks remain LAD-only; this action does not create or change Main.");
        }

        private static object Rollback(PlcSoftware plc, Dictionary<string, PlcBlock> before, List<string> deleted,
            List<Dictionary<string, object>> backups, Dictionary<string, object> baseline)
        {
            var removed = new List<string>();
            var restored = new List<string>();
            string error = null;
            try
            {
                Dictionary<string, PlcBlock> now = RootBlocks(plc);
                foreach (string name in now.Keys.ToList())
                {
                    if (!before.ContainsKey(name) || Contains(deleted, name))
                    {
                        now[name].Delete();
                        removed.Add(name);
                    }
                }
                foreach (Dictionary<string, object> backup in backups)
                {
                    string path = J.Str(backup, "export");
                    string name = J.Str(backup, "name");
                    plc.BlockGroup.Blocks.Import(new FileInfo(path), ImportOptions.Override);
                    restored.Add(name);
                }
                Dictionary<string, object> compile = (Dictionary<string, object>)TiaSession.Compile(plc, true);
                List<string> namesAfter = RootBlocks(plc).Keys.ToList();
                bool sameNames = namesAfter.Count == before.Count && namesAfter.All(n => before.ContainsKey(n));
                bool sameErrors = Convert.ToInt32(compile["errorCount"]) == Convert.ToInt32(baseline["errorCount"]);
                return J.Map("attempted", true, "removedNewOrReplaced", removed, "restoredFromBackup", restored,
                    "complete", sameNames && sameErrors, "blockNamesMatch", sameNames, "errorCountMatchesBaseline", sameErrors,
                    "compilation", compile);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return J.Map("attempted", true, "removedNewOrReplaced", removed, "restoredFromBackup", restored,
                "complete", false, "error", error, "backupDirectory", backups.Count > 0 ? Path.GetDirectoryName(J.Str(backups[0], "export")) : null);
        }
    }
}
