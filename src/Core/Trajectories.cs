using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Octus
{
    internal sealed class SavedStep
    {
        public string Verb { get; set; }
        public string Label { get; set; }
        public string Role { get; set; }
        public string Input { get; set; }
        public string Expected { get; set; }
        public string Goal { get; set; }
        public bool Consequential { get; set; }

        public Candidate Bind(string request, Tree tree, bool edits)
        {
            if (!Enum.TryParse(Verb, out Op op) || !Enum.IsDefined(typeof(Op), op)) return null;
            var matches = Candidates.Build(request + " " + Label, tree, Input, edits)
                .Where(c => c.Operation == op && c.Target.Label == Label && c.Target.Role == Role).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        public static SavedStep After(Candidate c, Tree tree, Subgoal goal) => new()
        {
            Verb = c.Operation.ToString(), Label = c.Target.Label, Role = c.Target.Role, Input = c.Input,
            Goal = goal.DoneWhen, Consequential = goal.Consequential, Expected = Trajectories.State(tree)
        };
    }

    internal sealed class Trajectories
    {
        readonly string directory;
        readonly byte[] entropy = Encoding.UTF8.GetBytes("Octus-trajectory-v1");
        public Trajectories(string data) => directory = Path.Combine(data, "trajectories");

        static string Hash(string text)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
        }

        // Compare semantic state, not HWNDs, process-local UIA IDs or monitor coordinates.
        public static string State(Tree tree) => Json.Write(new
        {
            app = tree.App.ToString(), location = tree.Location,
            controls = tree.Nodes.Where(n => Candidates.Eligible(tree, n))
                .Select(n => new { n.Role, n.Label, n.Value, n.Selected, actions = n.Operations.Select(x => x.ToString()).ToArray() }).ToArray()
        });

        public static string Key(string request, Tree tree) =>
            Hash(Json.Write(new { intent = request.Trim().ToLowerInvariant(), app = tree.App.ToString(), signature = Hash(State(tree)) }));

        string Filename(string key)
        {
            if (key.Length != 64 || !key.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid trajectory ID.");
            return Path.Combine(directory, key + ".bin");
        }

        public SavedStep[] Load(string key)
        {
            try
            {
                var path = Filename(key);
                if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
                var data = Json.Read<Entry>(Encoding.UTF8.GetString(bytes));
                if (data?.Key != key || data.Steps == null || data.Steps.Length == 0 || data.Steps.Length > 24 ||
                    data.Steps.Any(s => s == null || string.IsNullOrEmpty(s.Expected))) return null;
                return data.Steps;
            }
            catch (Exception e) when (e is CryptographicException || e is IOException || e is UnauthorizedAccessException ||
                                      e is ArgumentException || e is InvalidOperationException || e is FormatException)
            { return null; }
        }

        public bool Save(string key, List<SavedStep> steps)
        {
            if (steps.Count < 1 || steps.Count > 24) return false;
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(Json.Write(new Entry { Key = key, Steps = steps.ToArray() }));
                if (plain.Length > 950000) return false;
                var blob = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(directory);
                string path = Filename(key);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, blob);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return true;
            }
            catch (Exception e) when (e is CryptographicException || e is IOException || e is UnauthorizedAccessException ||
                                      e is InvalidOperationException || e is ArgumentException)
            { return false; }
        }

        sealed class Entry
        {
            public string Key { get; set; }
            public SavedStep[] Steps { get; set; }
        }
    }
}
