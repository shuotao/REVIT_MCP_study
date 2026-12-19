using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RevitMCP.Core
{
    // One instance per tool call. The index supplies absolute paths under root.
    internal sealed class MaterialImageMatcher
    {
        private readonly string root;
        private readonly Dictionary<string, (string Digest, string Error)> cache =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

        internal MaterialImageMatcher(string root) { this.root = new DirectoryInfo(root).FullName; }

        internal static bool IsBitmap(string name) =>
            name?.Trim().EndsWith("_Bitmap", StringComparison.OrdinalIgnoreCase) == true;

        internal static Regex MaterialFolder(string name, long id)
        {
            string raw = (name ?? "").Trim();
            string safe = Regex.Replace(raw, @"[\x00-\x1f<>:""/\\|?*]", "_").TrimEnd(' ', '.');
            if (safe.Length == 0) safe = "Material_" + id;
            if (Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) safe = "_" + safe;
            return new Regex(@"\A(?:" + Regex.Escape(raw) + "|" + Regex.Escape(safe) +
                @"(?: \[" + id + @"(?:-\d+)?\])?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private bool InMaterialFolder(string path, Regex[] patterns)
        {
            for (var dir = new FileInfo(path).Directory; dir != null; dir = dir.Parent)
            {
                if (patterns.Any(p => p.IsMatch(dir.Name.Trim()))) return true;
                if (string.Equals(dir.FullName.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
            }
            return false;
        }

        internal sealed class Match
        {
            public string MatchScope { get; set; } = "global_filename";
            public string[] Candidates { get; set; } = Array.Empty<string>();
            public string ConflictReason { get; set; } = "";
            public Dictionary<string, string> HashErrors { get; } = new Dictionary<string, string>();
            public bool IdenticalDuplicates => Candidates.Length > 1 && ConflictReason.Length == 0;
        }

        internal Match Resolve(IEnumerable<string> paths, Regex[] materials)
        {
            var sorted = paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.Ordinal).ToArray();
            var local = sorted.Where(p => InMaterialFolder(p, materials)).ToArray();
            var match = new Match { Candidates = local.Length > 0 ? local : sorted,
                MatchScope = local.Length > 0 ? "material_folder" : "global_filename" };
            if (match.Candidates.Length < 2) return match;

            var digests = new HashSet<string>();
            foreach (string path in match.Candidates)
            {
                if (!cache.TryGetValue(path, out var value))
                {
                    try
                    {
                        using (var stream = File.OpenRead(path))
                        using (var hash = SHA256.Create())
                            value = (Convert.ToBase64String(hash.ComputeHash(stream)), "");
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                    {
                        value = ("", ex.Message);
                    }
                    cache[path] = value;
                }
                if (value.Error.Length > 0) match.HashErrors[path] = value.Error;
                else digests.Add(value.Digest);
            }
            if (match.HashErrors.Count > 0) match.ConflictReason = "hash_read_failure";
            else if (digests.Count > 1) match.ConflictReason = "different_content";
            return match;
        }
    }
}
