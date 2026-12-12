using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace StrataTray.Infra
{
    // JavaScriptSerializer.DeserializeObject gives dictionaries, object[] and boxed numbers;
    // these read them without caring whether a key is missing or has the wrong type.
    static class J
    {
        public static object Get(object node, string key)
        {
            var d = node as IDictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static object Path(object node, params string[] keys)
        {
            foreach (var k in keys) node = Get(node, k);
            return node;
        }

        public static double? Num(object v)
        {
            if (v == null || v is string || v is bool) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return null; }
        }

        public static double? Num(object node, string key) { return Num(Get(node, key)); }

        public static string Str(object v) { return v as string; }

        public static string Str(object node, string key) { return Get(node, key) as string; }

        public static IList List(object v) { return v as IList ?? new object[0]; }

        public static object First(object v)
        {
            var list = v as IList;
            return list != null && list.Count > 0 ? list[0] : null;
        }

        public static List<double> Series(object v, double scale = 1)
        {
            var result = new List<double>();
            foreach (var x in List(v)) result.Add((Num(x) ?? 0) * scale);
            return result;
        }
    }
}
