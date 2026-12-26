using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Jamroom
{
    /// <summary>
    /// Decides which project files are shared. Every path that arrives over the network goes through
    /// <see cref="IsShared"/>, so a peer can never write outside Assets, Packages or ProjectSettings.
    /// </summary>
    public static class ProjectPath
    {
        public static readonly string[] Roots = { "Assets", "Packages", "ProjectSettings" };

        /// <summary>Everyone installs Jamroom themselves, so a session never replaces the code that runs it.</summary>
        public const string OwnPackage = "com.maipaengine.jamroom";

        static readonly HashSet<string> IgnoredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".DS_Store", "Thumbs.db", "desktop.ini", ".git", ".svn", ".hg", ".vs", ".idea" };

        static readonly HashSet<string> WindowsDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static bool IsShared(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 1024) return false;
            var parts = path.Split('/');
            if (parts.Length < 2 || Array.IndexOf(Roots, parts[0]) < 0) return false;
            foreach (var part in parts)
                if (!IsSafeName(part)) return false;
            if (parts[0] == "Packages" && parts[1].Equals(OwnPackage, StringComparison.OrdinalIgnoreCase)) return false;
            // Every editor owns its own version stamp. Mismatches are reported when joining instead.
            return path != "ProjectSettings/ProjectVersion.txt";
        }

        public static bool IsSafeName(string name)
        {
            if (name.Length == 0 || name == "." || name == "..") return false;
            if (name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal)) return false;
            foreach (var c in name)
                if (c < ' ' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') return false;
            var dot = name.IndexOf('.');
            if (WindowsDevices.Contains(dot < 0 ? name : name.Substring(0, dot))) return false;
            return !IgnoredNames.Contains(name);
        }

        public static string Absolute(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>True when Unity imports the file, which means it has (or will get) a .meta companion.</summary>
        public static bool HasMeta(string path)
        {
            var parts = path.Split('/');
            if (parts[0] == "ProjectSettings" || (parts[0] == "Packages" && parts.Length < 3)) return false;
            for (var i = 1; i < parts.Length; i++)
            {
                var n = parts[i];
                if (n[0] == '.' || n[n.Length - 1] == '~' || n.Equals("cvs", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Case-exact existence check, so renaming Foo.cs to foo.cs works on case-insensitive disks. Lists every folder
        /// on the way, so use it for single files and not for whole projects.
        /// </summary>
        public static bool ExistsExact(string root, string path)
        {
            if (!File.Exists(Absolute(root, path))) return false;
            var current = root;
            foreach (var part in path.Split('/'))
            {
                if (ActualName(current, part) != part) return false;
                current = Path.Combine(current, part);
            }
            return true;
        }

        /// <summary>How an existing file or folder is really spelled. Prefers an exact match.</summary>
        static string ActualName(string folder, string name)
        {
            string other = null;
            foreach (var e in Directory.EnumerateFileSystemEntries(folder))
            {
                var n = Path.GetFileName(e);
                if (n == name) return n;
                if (n.Equals(name, StringComparison.OrdinalIgnoreCase)) other = n;
            }
            return other;
        }

        /// <summary>
        /// On a case-insensitive disk, renames existing folders and files whose case differs from
        /// <paramref name="path"/>. Returns the old spelling of the whole path.
        /// </summary>
        public static string FixCase(string root, string path)
        {
            var old = "";
            var current = root;
            foreach (var part in path.Split('/'))
            {
                var next = Path.Combine(current, part);
                var actual = part;
                if (File.Exists(next) || Directory.Exists(next))
                {
                    actual = ActualName(current, part) ?? part;
                    if (actual != part)
                    {
                        var from = Path.Combine(current, actual);
                        var temp = next + ".jamroom-rename~";
                        if (Directory.Exists(from)) { Directory.Move(from, temp); Directory.Move(temp, next); }
                        else { File.Move(from, temp); File.Move(temp, next); }
                    }
                }
                old += (old == "" ? "" : "/") + actual;
                current = next;
            }
            return old;
        }

        /// <summary>True if any folder between the project root and the file is a link that could lead elsewhere.</summary>
        public static bool CrossesLink(string root, string path)
        {
            var parts = path.Split('/');
            var current = root;
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                if (!Directory.Exists(current) && !File.Exists(current)) return false;
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }

        public static IEnumerable<string> Enumerate(string root)
        {
            var stack = new Stack<string>();
            foreach (var r in Roots) stack.Push(r);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                var info = new DirectoryInfo(Absolute(root, dir));
                if (!info.Exists) continue;
                foreach (var entry in info.EnumerateFileSystemInfos())
                {
                    if (!IsSafeName(entry.Name) || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var path = dir + "/" + entry.Name;
                    if ((entry.Attributes & FileAttributes.Directory) != 0) stack.Push(path);
                    else if (IsShared(path)) yield return path;
                }
            }
        }

        public static bool IsHash(string hash)
        {
            if (hash == null || hash.Length != 64) return false;
            foreach (var c in hash)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        public static string HashFile(string absolute)
        {
            using (var sha = SHA256.Create())
            using (var f = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                return Hex(sha.ComputeHash(f));
        }

        public static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        public static void WriteAtomic(string absolute, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(absolute));
            var temp = absolute + ".new";
            File.WriteAllText(temp, text);
            MoveOver(temp, absolute);
        }

        public static void MoveOver(string from, string to)
        {
            if (File.Exists(to))
            {
                File.SetAttributes(to, FileAttributes.Normal);
                try { File.Replace(from, to, null); return; }
                catch (IOException) { File.Delete(to); }
                catch (PlatformNotSupportedException) { File.Delete(to); }
            }
            File.Move(from, to);
        }
    }
}
