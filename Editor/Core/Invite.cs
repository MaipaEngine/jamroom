using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Jamroom
{
    /// <summary>Everything a friend needs to join: where the host is, and the secret that encrypts the session.</summary>
    public sealed class Invite
    {
        const string Prefix = "jam1-";
        public const int DefaultPort = 47800;

        public List<string> Addresses = new List<string>();
        public int Port = DefaultPort;
        public byte[] Secret;
        public string Room = "";

        public override string ToString()
        {
            var plain = Encoding.UTF8.GetBytes(Json.Write(new JObj
            {
                ["h"] = Addresses, ["p"] = Port, ["s"] = Convert.ToBase64String(Secret), ["r"] = Room
            }));
            return Prefix + Convert.ToBase64String(plain).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static bool TryParse(string text, out Invite invite)
        {
            invite = null;
            text = (text ?? "").Trim();
            if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            try
            {
                var b64 = text.Substring(Prefix.Length).Replace('-', '+').Replace('_', '/');
                b64 += new string('=', (4 - b64.Length % 4) % 4);
                var o = Json.ParseObject(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
                var result = new Invite { Port = (int)o.Long("p"), Secret = Convert.FromBase64String(o.Str("s")), Room = o.Str("r") };
                foreach (var h in o.List("h"))
                    if (h is string s && s.Length > 0) result.Addresses.Add(s);
                if (result.Secret.Length < 16 || result.Addresses.Count == 0 || result.Port < 1 || result.Port > 65535) return false;
                invite = result;
                return true;
            }
            catch (FormatException) { return false; }
        }

        /// <summary>This machine's IPv4 addresses, including VPN ones such as Tailscale.</summary>
        public static List<string> LocalAddresses()
        {
            var result = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus == OperationalStatus.Down || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address)) continue;
                    var text = a.Address.ToString();
                    if (!text.StartsWith("169.254.", StringComparison.Ordinal) && !result.Contains(text)) result.Add(text);
                }
            }
            return result;
        }
    }
}
