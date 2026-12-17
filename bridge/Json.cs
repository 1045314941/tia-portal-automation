using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace DshTia
{
    public static class J
    {
        public static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

        public static Dictionary<string, object> Parse(string s)
        {
            return Ser.Deserialize<Dictionary<string, object>>(s);
        }

        public static string Json(object o)
        {
            return Ser.Serialize(o);
        }

        public static Dictionary<string, object> Obj(object o)
        {
            return o as Dictionary<string, object>;
        }

        public static string Str(Dictionary<string, object> o, string key, string def = null)
        {
            object v;
            if (o == null || !o.TryGetValue(key, out v) || v == null) return def;
            if (v is string) return (string)v;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static bool Bool(Dictionary<string, object> o, string key, bool def = false)
        {
            object v;
            if (o == null || !o.TryGetValue(key, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            bool b;
            if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b)) return b;
            return def;
        }

        public static int Int(Dictionary<string, object> o, string key, int def = 0)
        {
            object v;
            if (o == null || !o.TryGetValue(key, out v) || v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch { return def; }
        }

        public static bool Has(Dictionary<string, object> o, string key)
        {
            return o != null && o.ContainsKey(key) && o[key] != null;
        }

        public static string ScalarString(object v)
        {
            if (v == null) return null;
            if (v is string) return (string)v;
            if (v is bool) return ((bool)v) ? "true" : "false";
            if (v is double) return ((double)v).ToString("R", CultureInfo.InvariantCulture);
            if (v is float) return ((float)v).ToString("R", CultureInfo.InvariantCulture);
            if (v is decimal) return ((decimal)v).ToString(CultureInfo.InvariantCulture);
            if (v is int || v is long || v is short || v is byte) return Convert.ToString(v, CultureInfo.InvariantCulture);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static object Get(Dictionary<string, object> o, string key)
        {
            object v;
            if (o == null) return null;
            o.TryGetValue(key, out v);
            return v;
        }

        public static Dictionary<string, object> Map(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        public static List<object> List(IEnumerable<object> items)
        {
            return new List<object>(items);
        }
    }

    public class BridgeException : Exception
    {
        public string Code { get; private set; }
        public object Details { get; private set; }
        public BridgeException(string code, string message, object details = null) : base(message)
        {
            Code = code;
            Details = details;
        }
    }
}
