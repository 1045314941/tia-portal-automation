using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DshTia
{
    public static class Program
    {
        public const string Version = "0.2.0";
        private static string _dataDir;
        private static string _token;
        private static int _port;
        private static string _apiDir;
        private static readonly object LogLock = new object();

        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            _apiDir = Environment.GetEnvironmentVariable("DSH_TIA_API_DIR");
            if (string.IsNullOrEmpty(_apiDir)) _apiDir = @"C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20";
            AppDomain.CurrentDomain.AssemblyResolve += ResolveTiaAssembly;
            try
            {
                string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
                _dataDir = Environment.GetEnvironmentVariable("DSH_TIA_DATA_DIR");
                _port = 47625;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--data" && i + 1 < args.Length) _dataDir = args[++i];
                    else if (args[i] == "--port" && i + 1 < args.Length) _port = int.Parse(args[++i]);
                }
                if (string.IsNullOrEmpty(_dataDir))
                    _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshTiaAutomation");
                Directory.CreateDirectory(_dataDir);
                Directory.CreateDirectory(Path.Combine(_dataDir, "logs"));
                Directory.CreateDirectory(Path.Combine(_dataDir, "work"));
                Directory.CreateDirectory(Path.Combine(_dataDir, "backups"));
                Directory.CreateDirectory(Path.Combine(_dataDir, "export"));
                TiaSession.Initialize(_dataDir);
                if (cmd == "serve") return Serve();
                Console.Error.WriteLine("Usage: TiaBridge.exe serve [--port 47625] [--data <directory>]");
                return 2;
            }
            catch (Exception ex)
            {
                Log("FATAL " + ex);
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
        }

        private static Assembly ResolveTiaAssembly(object sender, ResolveEventArgs e)
        {
            try
            {
                string name = new AssemblyName(e.Name).Name;
                if (string.IsNullOrEmpty(name)) return null;
                string p = Path.Combine(_apiDir, name + ".dll");
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            catch { }
            return null;
        }

        public static string DataDir { get { return _dataDir; } }

        public static void Log(string message)
        {
            try
            {
                lock (LogLock)
                {
                    string dir = _dataDir;
                    if (string.IsNullOrEmpty(dir))
                        dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshTiaAutomation");
                    Directory.CreateDirectory(Path.Combine(dir, "logs"));
                    File.AppendAllText(Path.Combine(dir, "logs", "bridge.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        private static void EnsureToken()
        {
            string tokenFile = Path.Combine(_dataDir, "bridge.json");
            if (File.Exists(tokenFile))
            {
                try
                {
                    var cfg = J.Parse(File.ReadAllText(tokenFile, Encoding.UTF8));
                    _token = J.Str(cfg, "token");
                }
                catch { _token = null; }
            }
            if (string.IsNullOrEmpty(_token))
            {
                byte[] bytes = new byte[32];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                var sb = new StringBuilder(64);
                foreach (byte b in bytes) sb.Append(b.ToString("x2"));
                _token = sb.ToString();
            }
            File.WriteAllText(tokenFile, J.Json(J.Map("port", _port, "token", _token, "pid", System.Diagnostics.Process.GetCurrentProcess().Id,
                "version", Version, "dataDir", _dataDir)), new UTF8Encoding(false));
        }

        private static int Serve()
        {
            EnsureToken();
            var listener = new TcpListener(IPAddress.Loopback, _port);
            try { listener.Start(); }
            catch (SocketException ex)
            {
                Log("LISTEN FAILED " + _port + " " + ex.Message);
                Console.Error.WriteLine("Cannot listen on 127.0.0.1:" + _port + ": " + ex.Message);
                return 1;
            }
            Log("LISTENING 127.0.0.1:" + _port + " version=" + Version);
            Console.WriteLine("DSH TIA bridge listening on 127.0.0.1:" + _port);
            while (true)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                    client.ReceiveTimeout = 30000;
                    client.SendTimeout = 300000;
                    HandleClient(client);
                }
                catch (Exception ex)
                {
                    Log("CONNECTION ERROR " + ex.Message);
                }
                finally
                {
                    if (client != null) { try { client.Close(); } catch { } }
                }
            }
        }

        private static int FindHeaderEnd(byte[] b, int length)
        {
            for (int i = 0; i + 3 < length; i++)
                if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            return -1;
        }

        private static void HandleClient(TcpClient client)
        {
            NetworkStream stream = client.GetStream();
            var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0) return;
                buffer.Write(chunk, 0, n);
                if (buffer.Length > 1024 * 1024) throw new Exception("Request headers too large");
                headerEnd = FindHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
            }
            byte[] all = buffer.ToArray();
            string header = Encoding.ASCII.GetString(all, 0, headerEnd);
            string[] lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            string method = first.Length > 0 ? first[0] : "";
            string path = first.Length > 1 ? first[1] : "/";
            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0 && lines[i].Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(lines[i].Substring(colon + 1).Trim(), out contentLength);
            }
            if (contentLength < 0 || contentLength > 16 * 1024 * 1024) throw new Exception("Invalid request length");
            int bodyStart = headerEnd + 4;
            while (all.Length < bodyStart + contentLength)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0) break;
                buffer.Write(chunk, 0, n);
                all = buffer.ToArray();
            }
            string body = all.Length > bodyStart ? Encoding.UTF8.GetString(all, bodyStart, Math.Min(contentLength, all.Length - bodyStart)) : "";
            if (method == "GET" && path == "/health")
            {
                WriteResponse(stream, 200, J.Map("ok", true, "version", Version,
                    "pid", System.Diagnostics.Process.GetCurrentProcess().Id, "tiaConnected", TiaSession.Connected));
                return;
            }
            if (method != "POST" || (path != "/rpc" && path != "/shutdown"))
            {
                WriteResponse(stream, 404, J.Map("ok", false, "error", J.Map("code", "NOT_FOUND", "message", "Unknown endpoint")));
                return;
            }
            string supplied = "";
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0 && lines[i].Substring(0, colon).Trim().Equals("X-Dsh-Tia-Token", StringComparison.OrdinalIgnoreCase))
                    supplied = lines[i].Substring(colon + 1).Trim();
            }
            if (!ConstantTimeEquals(supplied, _token))
            {
                WriteResponse(stream, 401, J.Map("ok", false, "error", J.Map("code", "UNAUTHORIZED", "message", "Invalid bridge token")));
                return;
            }
            if (path == "/shutdown")
            {
                WriteResponse(stream, 200, J.Map("ok", true));
                try { TiaSession.Dispose(); } catch { }
                Thread.Sleep(100);
                Environment.Exit(0);
                return;
            }
            try
            {
                var req = J.Parse(body);
                string action = J.Str(req, "action", "");
                Log("RPC " + action + " " + J.Str(req, "op", "") + " " + J.Str(req, "plc", "") + "/" + J.Str(req, "block", "") + "/" + J.Str(req, "target", "") + "/" + J.Str(req, "screen", ""));
                object data = Dispatch(action, req);
                WriteResponse(stream, 200, J.Map("ok", true, "data", data));
            }
            catch (Exception ex)
            {
                Exception real = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                var be = real as BridgeException;
                string code = be != null ? be.Code : "TIA_BRIDGE_ERROR";
                string message = real.Message;
                if (real.GetType().Name.IndexOf("Security", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("Openness API", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("access rights", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("Authorize", StringComparison.OrdinalIgnoreCase) >= 0)
                    code = "TIA_ACCESS_DENIED";
                Log("RPC ERROR " + code + " " + real.GetType().FullName + ": " + real.Message);
                var err = J.Map("code", code, "message", message, "type", real.GetType().FullName);
                if (be != null && be.Details != null) err["details"] = be.Details;
                if (code == "TIA_ACCESS_DENIED") err["hint"] = "The bridge process needs TIA Portal Openness access. Run scripts/ensure-bridge.ps1 once from an elevated PowerShell; it updates the whitelist and hosts the bridge in a scheduled task with the Siemens TIA Openness group.";
                WriteResponse(stream, 200, J.Map("ok", false, "error", err));
            }
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static void WriteResponse(NetworkStream stream, int status, object payload)
        {
            byte[] body = Encoding.UTF8.GetBytes(J.Json(payload));
            string reason = status == 200 ? "OK" : status == 401 ? "Unauthorized" : status == 404 ? "Not Found" : "Error";
            string head = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(head);
            stream.Write(hb, 0, hb.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        public static object Dispatch(string action, Dictionary<string, object> req)
        {
            switch (action)
            {
                case "status": return TiaSession.Status();
                case "open": return TiaSession.Open(J.Str(req, "path", ""), J.Bool(req, "saveOnClose", false));
                case "save": return TiaSession.Save();
                case "close": return TiaSession.Close(J.Bool(req, "save", true));
                case "overview": return TiaSession.Overview();
                case "compile":
                {
                    TiaTarget plc = TiaSession.ResolvePlc(J.Str(req, "plc", ""));
                    return J.Map("plc", plc.Name, "kind", plc.Kind, "compilation", TiaSession.Compile(plc.Software, true));
                }
                case "ladder": return LadderEditor.Handle(req);
                case "scl": return SclEditor.Handle(req);
                case "hmi": return HmiEditor.Handle(req);
                default: throw new BridgeException("UNKNOWN_ACTION", "Unknown bridge action: " + action);
            }
        }
    }
}
