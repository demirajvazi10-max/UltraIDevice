using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace UltraIDevice
{
    /// <summary>
    /// Mali čitač/pisač XML property list-a (plist). Apple-ovi plist fajlovi na
    /// telefonu su često binarni — njih prvo pretvaramo u XML alatom plistutil
    /// (ide u paketu alata), pa ovde čitamo. Podržava: dict, array, string,
    /// integer, real, true/false, data, date.
    /// </summary>
    public static class PlistXml
    {
        public static object Parse(string xml)
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root ?? throw new FormatException("Empty plist");
            var first = root.Elements().FirstOrDefault() ?? throw new FormatException("Empty plist");
            return ReadValue(first);
        }

        private static object ReadValue(XElement e)
        {
            switch (e.Name.LocalName)
            {
                case "dict":
                {
                    var d = new Dictionary<string, object>();
                    var items = e.Elements().ToList();
                    for (int i = 0; i + 1 < items.Count; i += 2)
                        if (items[i].Name.LocalName == "key")
                            d[items[i].Value] = ReadValue(items[i + 1]);
                    return d;
                }
                case "array": return e.Elements().Select(ReadValue).ToList();
                case "string": return e.Value;
                case "integer": return long.Parse(e.Value.Trim(), CultureInfo.InvariantCulture);
                case "real": return double.Parse(e.Value.Trim(), CultureInfo.InvariantCulture);
                case "true": return true;
                case "false": return false;
                case "data": return Convert.FromBase64String(string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c))));
                case "date": return DateTime.Parse(e.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
                default: return e.Value;
            }
        }

        public static string Write(object value)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
            sb.Append("<plist version=\"1.0\">\n");
            WriteValue(sb, value, 0);
            sb.Append("</plist>\n");
            return sb.ToString();
        }

        private static string Esc(string s) => System.Security.SecurityElement.Escape(s ?? "") ?? "";

        private static void WriteValue(StringBuilder sb, object v, int depth)
        {
            string ind = new string('\t', depth);
            switch (v)
            {
                case Dictionary<string, object> d:
                    sb.Append(ind).Append("<dict>\n");
                    foreach (var kv in d)
                    {
                        sb.Append(ind).Append('\t').Append("<key>").Append(Esc(kv.Key)).Append("</key>\n");
                        WriteValue(sb, kv.Value, depth + 1);
                    }
                    sb.Append(ind).Append("</dict>\n");
                    break;
                case IEnumerable<object> list when v is not string:
                    sb.Append(ind).Append("<array>\n");
                    foreach (var x in list) WriteValue(sb, x, depth + 1);
                    sb.Append(ind).Append("</array>\n");
                    break;
                case bool b:
                    sb.Append(ind).Append(b ? "<true/>" : "<false/>").Append('\n');
                    break;
                case int or long or uint or ulong or short:
                    sb.Append(ind).Append("<integer>").Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append("</integer>\n");
                    break;
                case double or float or decimal:
                    sb.Append(ind).Append("<real>").Append(Convert.ToDouble(v).ToString("R", CultureInfo.InvariantCulture)).Append("</real>\n");
                    break;
                case byte[] data:
                    sb.Append(ind).Append("<data>").Append(Convert.ToBase64String(data)).Append("</data>\n");
                    break;
                case DateTime dt:
                    sb.Append(ind).Append("<date>").Append(dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append("</date>\n");
                    break;
                default:
                    sb.Append(ind).Append("<string>").Append(Esc(Convert.ToString(v, CultureInfo.InvariantCulture))).Append("</string>\n");
                    break;
            }
        }
    }
}
