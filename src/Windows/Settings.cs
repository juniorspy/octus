using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Octus
{
    internal static class Settings
    {
        public static readonly string Data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Octus");

        public static void Initialize()
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
            ServicePointManager.DefaultConnectionLimit = 12;
        }

        public static string Key(string provider)
        {
            // A key entered in Octus comes before one set in Windows.
            string saved = Saved(provider);
            if (saved.Length > 0) return saved;
            string name = provider.ToUpperInvariant() + "_API_KEY";
            var configured = Environment.GetEnvironmentVariable(name) ??
                Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
            return (configured ?? "").Trim();
        }

        static string KeyFile(string provider, string folder) =>
            Path.Combine(folder ?? Data, provider.ToLowerInvariant() + ".key");

        // It goes in an HTTP header, so only visible ASCII is accepted.
        internal static bool Plausible(string key) => key.Length >= 8 && key.All(c => c > ' ' && c < 127);

        // The same format as Set-Key.ps1.
        internal static void SaveKey(string provider, string key, string folder = null)
        {
            if (!Plausible(key)) throw new ArgumentException("key");
            byte[] plain = Encoding.Unicode.GetBytes(key);
            try
            {
                var bytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(folder ?? Data);
                File.WriteAllText(KeyFile(provider, folder), string.Concat(bytes.Select(b => b.ToString("x2"))), Encoding.ASCII);
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal static string Saved(string provider, string folder = null)
        {
            var path = KeyFile(provider, folder);
            if (!File.Exists(path)) return "";
            try
            {
                // ConvertFrom-SecureString on Windows writes DPAPI bytes as hexadecimal.
                string hex = File.ReadAllText(path, Encoding.ASCII).Trim();
                byte[] bytes = Enumerable.Range(0, hex.Length / 2)
                    .Select(i => byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber)).ToArray();
                var plain = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
                try { return Encoding.Unicode.GetString(plain).Trim(); }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is FormatException)
            { return ""; }
        }

        internal static void CleanChild(ProcessStartInfo info)
        {
            // The assistant CLIs use their own signed-in accounts.
            foreach (var k in info.EnvironmentVariables.Keys.Cast<string>().ToArray())
            {
                if (k.EndsWith("_KEY", StringComparison.OrdinalIgnoreCase) ||
                    k.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("CODEX_AUTH", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("CLAUDE_CODE_USE_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("CLAUDE_CODE_OAUTH", StringComparison.OrdinalIgnoreCase))
                    info.EnvironmentVariables.Remove(k);
            }
        }
    }
}
