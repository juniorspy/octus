using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static class CliProcess
    {
        internal static string Quote(string arg)
        {
            var b = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                b.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
                b.Append(c);
                slashes = 0;
            }
            return b.Append('\\', slashes * 2).Append('"').ToString();
        }

        internal static ProcessStartInfo StartInfo(string exe, string args, string folder = null)
        {
            folder ??= Path.Combine(Settings.Data, "planner");
            Directory.CreateDirectory(folder);
            var info = new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            Settings.CleanChild(info);
            return info;
        }

        internal static async Task RunAsync(ProcessStartInfo info, Action<string> line, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var child = new Process { StartInfo = info };
            if (!child.Start()) throw new OctusException("provider_start", "Could not start the local provider.");
            void Stop()
            {
                try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
            }
            using var interrupted = ct.Register(Stop);
            try
            {
                var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                child.StandardInput.Close();
                int size = 0;
                string text;
                while ((text = await child.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((size += text.Length) > 1024 * 1024) throw new OctusException("provider_failed", "The local provider returned too much data.");
                    line(text);
                }
                await drain.ConfigureAwait(false);
                if (!child.WaitForExit(2000)) throw new OctusException("provider_timeout", "The local provider did not exit.");
                ct.ThrowIfCancellationRequested();
                if (child.ExitCode != 0) throw new OctusException("provider_failed", "The local provider stopped. Check its sign-in and limits.");
            }
            finally { Stop(); }
        }
    }
}
