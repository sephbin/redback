using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Redback.Components.Core.Icml
{
    /// <summary>
    /// yaml.safe_load equivalent: parses with YamlDotNet and resolves plain scalars with PyYAML's
    /// YAML 1.1 rules (yes/no/on/off booleans, floats need a '.', etc.) so option files type the same.
    /// </summary>
    public static class PyYaml
    {
        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        public static object SafeLoad(string text)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0) return null;
            return Convert(stream.Documents[0].RootNode);
        }

        private static object Convert(YamlNode node)
        {
            switch (node)
            {
                case YamlMappingNode map:
                    var d = new Dictionary<string, object>();
                    foreach (var kv in map.Children)
                        d[PyCompat.PyText.Str(Convert(kv.Key))] = Convert(kv.Value);
                    return d;
                case YamlSequenceNode seq:
                    return seq.Children.Select(Convert).ToList();
                case YamlScalarNode sc:
                    if (sc.Style != YamlDotNet.Core.ScalarStyle.Plain) return sc.Value;
                    if (!sc.Tag.IsEmpty)
                    {
                        string tag = sc.Tag.Value;
                        if (tag.EndsWith(":str")) return sc.Value;
                    }
                    return Resolve(sc.Value);
                default:
                    return null;
            }
        }

        private static readonly Regex NullRe = new Regex(@"^(?:~|null|Null|NULL|)$");
        private static readonly Regex TrueRe = new Regex(@"^(?:yes|Yes|YES|true|True|TRUE|on|On|ON)$");
        private static readonly Regex FalseRe = new Regex(@"^(?:no|No|NO|false|False|FALSE|off|Off|OFF)$");
        private static readonly Regex IntRe = new Regex(@"^(?:[-+]?0b[0-1_]+|[-+]?0[0-7_]+|[-+]?(?:0|[1-9][0-9_]*)|[-+]?0x[0-9a-fA-F_]+|[-+]?[1-9][0-9_]*(?::[0-5]?[0-9])+)$");
        private static readonly Regex FloatRe = new Regex(@"^(?:[-+]?(?:[0-9][0-9_]*)\.[0-9_]*(?:[eE][-+][0-9]+)?|\.[0-9_]+(?:[eE][-+][0-9]+)?|[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+\.[0-9_]*|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))$");

        public static object Resolve(string v)
        {
            if (NullRe.IsMatch(v)) return null;
            if (TrueRe.IsMatch(v)) return true;
            if (FalseRe.IsMatch(v)) return false;
            if (IntRe.IsMatch(v)) return ParseInt(v);
            if (FloatRe.IsMatch(v)) return ParseFloat(v);
            return v;
        }

        private static object ParseInt(string v)
        {
            string s = v.Replace("_", "");
            int sign = 1;
            if (s[0] == '-' || s[0] == '+') { if (s[0] == '-') sign = -1; s = s.Substring(1); }
            long val;
            if (s == "0") val = 0;
            else if (s.StartsWith("0b")) val = System.Convert.ToInt64(s.Substring(2), 2);
            else if (s.StartsWith("0x")) val = System.Convert.ToInt64(s.Substring(2), 16);
            else if (s.StartsWith("0")) val = System.Convert.ToInt64(s.Substring(1), 8);
            else if (s.Contains(":"))
            {
                val = 0;
                foreach (var part in s.Split(':')) val = val * 60 + long.Parse(part, CI);
            }
            else val = long.Parse(s, CI);
            return sign * val;
        }

        private static object ParseFloat(string v)
        {
            string s = v.Replace("_", "").ToLowerInvariant();
            if (s.EndsWith(".inf")) return s.StartsWith("-") ? double.NegativeInfinity : double.PositiveInfinity;
            if (s == ".nan") return double.NaN;
            if (s.Contains(":"))
            {
                int sign = 1;
                if (s[0] == '-' || s[0] == '+') { if (s[0] == '-') sign = -1; s = s.Substring(1); }
                double val = 0;
                foreach (var part in s.Split(':')) val = val * 60 + double.Parse(part, CI);
                return sign * val;
            }
            return double.Parse(s, NumberStyles.Float, CI);
        }
    }
}
