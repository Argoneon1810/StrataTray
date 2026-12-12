using System.Globalization;

namespace StrataTray.Shared
{
    static class Fmt
    {
        public const double GiB = 1073741824.0;

        public static string N(double? n, int d)
        {
            return n == null || double.IsNaN(n.Value) ? "–" : n.Value.ToString("N" + d, CultureInfo.CurrentCulture);
        }

        public static string K(double? n)
        {
            if (n == null) return "–";
            return n.Value >= 1000 ? N(n.Value / 1000, n.Value >= 10000 ? 0 : 1) + "k" : N(n, 0);
        }

        public static string Ctx(double? n)
        {
            if (n != null && n.Value > 0 && n.Value % 1024 == 0) return N(n.Value / 1024, 0) + "K";
            return K(n);
        }
    }
}
