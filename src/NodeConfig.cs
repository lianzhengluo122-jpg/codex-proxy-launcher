using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexProxy
{
    // This launcher intentionally accepts one fixed layout. Only node credentials,
    // address and expected exit may vary. The embedded example is the reference.
    internal static class NodeConfig
    {
        static bool IsIPv4(string text)
        {
            IPAddress parsed;
            return IPAddress.TryParse(text, out parsed) && parsed.AddressFamily == AddressFamily.InterNetwork
                && parsed.ToString() == text && text != "192.0.2.1" && text != "0.0.0.0";
        }

        static string[] Lines(string s)
        {
            return s.Replace("\r\n","\n").TrimEnd('\n').Split('\n');
        }

        internal static string Parse(string text)
        {
            string[] expected;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Template.yaml"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                expected = Lines(reader.ReadToEnd());
            var actual = Lines(text);
            if (actual.Length != expected.Length)
                throw new InvalidDataException("配置行数已改变，请按 codex-proxy.example.yaml 恢复模板。");

            string exit = null;
            for (int i = 0; i < expected.Length; i++)
            {
                string original = expected[i], current = actual[i];
                int separator = original.IndexOf(": ",StringComparison.Ordinal);
                if (separator<0)
                {
                    if (current != original) throw InvalidLine(i);
                    continue;
                }
                string prefix = original.Substring(0,separator+2);
                if (!current.StartsWith(prefix,StringComparison.Ordinal)) throw InvalidLine(i);
                string value = current.Substring(prefix.Length);
                bool valid;
                int port;
                Guid id;
                switch (prefix)
                {
                    case "# expected-exit-ip: ":
                        valid = IsIPv4(value);
                        exit = value;
                        break;
                    case "    server: ":
                        valid = IsIPv4(value);
                        break;
                    case "    port: ":
                        valid = Regex.IsMatch(value,@"\A[1-9][0-9]{0,4}\z") &&
                            Int32.TryParse(value,out port) && port<=65535;
                        break;
                    case "    uuid: ":
                        valid = Regex.IsMatch(value,@"\A[0-9a-fA-F-]{36}\z") &&
                            Guid.TryParseExact(value,"D",out id) && id != Guid.Empty;
                        break;
                    case "    servername: ":
                        valid = value.Length<=253 && Uri.CheckHostName(value)==UriHostNameType.Dns &&
                            Regex.IsMatch(value,@"\A[A-Za-z0-9.-]+\z") && value!="example.org";
                        break;
                    case "      public-key: ":
                        valid = Regex.IsMatch(value,@"\A[A-Za-z0-9_-]{43}\z") && value!=new string('A',43);
                        break;
                    case "      short-id: ":
                        valid = Regex.IsMatch(value,@"\A(?:[0-9a-fA-F]{2}){1,8}\z");
                        break;
                    default:
                        valid = current == original;
                        break;
                }
                if (!valid) throw InvalidLine(i);
            }
            if (exit == null) throw new InvalidDataException("缺少 expected-exit-ip。");
            return exit;
        }
        static InvalidDataException InvalidLine(int index)
        {
            return new InvalidDataException("请检查 codex-proxy.yaml 第 " + (index+1) +
                " 行，填写实际节点参数并保留示例的缩进和规则。");
        }
    }
}
