using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;

namespace Jamroom
{
    /// <summary>Runs a real host and real clients over TCP against temporary project folders.</summary>
    static class Tests
    {
        static readonly string Temp = Path.Combine(Path.GetTempPath(), "jamroom-tests-" + Guid.NewGuid().ToString("N"));
        static int failures;

        sealed class Side : IDisposable
        {
            public string Root, State;
            public SyncClient Client;
            public Side(string name, Invite invite, bool share = true, string root = null)
            {
                Root = root ?? Path.Combine(Temp, name);
                State = Path.Combine(Root, "Library", "Jamroom");
                Directory.CreateDirectory(Path.Combine(Root, "Assets"));
                Name = name; Share = share;
                Connect(invite);
            }
            readonly string Name; readonly bool Share;
            public void Connect(Invite invite) { Client = new SyncClient(Root, State, invite, Name, Name, Share); Client.Start(); }
            public string At(string p) => ProjectPath.Absolute(Root, p);
            public void Write(string p, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(At(p)));
                File.WriteAllText(At(p), text);
                if (ProjectPath.HasMeta(p) && !File.Exists(At(p) + ".meta")) File.WriteAllText(At(p) + ".meta", "guid: " + p);
            }
            public string Read(string p) => ProjectPath.ExistsExact(Root, p) ? File.ReadAllText(At(p)) : null;
            public void Delete(string p) { File.Delete(At(p)); File.Delete(At(p) + ".meta"); }
            public Dictionary<string, string> Snapshot() => ProjectPath.Enumerate(Root).ToDictionary(p => p, p => ProjectPath.HashFile(At(p)));
            public List<Message> Drain() { var l = new List<Message>(); while (Client.Inbox.TryDequeue(out var m)) l.Add(m); return l; }
            public void Dispose() => Client.Dispose();
        }

        static bool Until(Func<bool> done, params Side[] sides)
        {
            var end = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < end)
            {
                foreach (var s in sides) s.Client.Apply();
                try { if (done()) return true; } catch (IOException) { }
                Thread.Sleep(20);
            }
            return false;
        }

        static bool Same(params Side[] sides)
        {
            var first = sides[0].Snapshot();
            return sides.Skip(1).All(s => { var o = s.Snapshot(); return o.Count == first.Count && o.All(e => first.TryGetValue(e.Key, out var h) && h == e.Value); });
        }

        static void Check(string what, bool ok)
        {
            Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) failures++;
        }

        static Invite Local(Host h) => h.CreateInvite(new[] { "127.0.0.1" });
        static Host NewHost(string name) { var h = new Host(Path.Combine(Temp, name)); h.Start(0); return h; }

        static int Main(string[] only)
        {
            Directory.CreateDirectory(Temp);
            var all = new Action[] { Paths, JsonRoundTrip, FileSync, Offline, Join, Seeding, Security, LiveOps, BigFile, ManyFiles, Chaos };
            try { foreach (var t in all) if (only.Length == 0 || only.Contains(t.Method.Name)) t(); }
            finally { Directory.Delete(Temp, true); }
            Console.WriteLine(failures == 0 ? "All passed" : failures + " FAILED");
            return failures == 0 ? 0 : 1;
        }

        static void Paths()
        {
            foreach (var bad in new[] { "../x", "Assets/../../x", "/etc/passwd", "Assets", "Library/x", "Assets/a\\..\\b", "Assets/C:/x", "Assets//x",
                         "Assets/./x", "Assets/nul.txt", "Assets/x.", "Assets/.git/hooks/x", "assets/x", "", "ProjectSettings/ProjectVersion.txt",
                         "Assets/a\0b", "Packages/com.maipaengine.jamroom/Editor/x.cs" })
                Check("rejects path '" + bad.Replace("\0", "\\0") + "'", !ProjectPath.IsShared(bad));
            foreach (var good in new[] { "Assets/a.cs", "Assets/Plugins/x86_64/lib.dll", "Packages/manifest.json", "ProjectSettings/TagManager.asset", "Assets/日本語/é.png" })
                Check("accepts path '" + good + "'", ProjectPath.IsShared(good));
        }

        static void JsonRoundTrip()
        {
            var o = new JObj { ["s"] = "q\"\\\n\u0001é😀\ud800", ["l"] = long.MaxValue, ["d"] = 0.1, ["b"] = true, ["n"] = null, ["a"] = new List<object> { 1L, "x" } };
            var back = Json.ParseObject(Json.Write(o));
            Check("JSON round trip", back.Str("s") == o.Str("s") && back.Long("l") == long.MaxValue && (double)back["d"] == 0.1 && back.Bool("b") && back.List("a").Count == 2);
            Check("invite round trip", Invite.TryParse(new Invite { Addresses = { "1.2.3.4" }, Secret = new byte[32], Room = "r" }.ToString(), out var i) && i.Addresses[0] == "1.2.3.4" && i.Room == "r");
            Check("bad invite rejected", !Invite.TryParse("jam1-zzz", out _) && !Invite.TryParse("hello", out _));
        }

        static void FileSync()
        {
            Console.WriteLine("Files");
            using (var h = NewHost("files-host"))
            using (var a = new Side("fa", Local(h)))
            {
                a.Write("Assets/Player.cs", "class Player {}");
                a.Write("Assets/Plugins/Tool/Tool.dll", "binary");
                a.Write("Packages/manifest.json", "{}");
                a.Write("Packages/com.other.plugin/package.json", "{}");
                a.Write("ProjectSettings/TagManager.asset", "tags");
                a.Write("Assets/Copy1.txt", "same content"); a.Write("Assets/Copy2.txt", "same content");
                a.Write("Library/secret.txt", "private");
                using (var b = new Side("fb", Local(h)))
                using (var c = new Side("fc", Local(h)))
                {
                    var all = new[] { a, b, c };
                    Check("three projects become identical", Until(() => b.Read("Assets/Copy2.txt") != null && Same(all), all));
                    Check("plugins, packages and settings arrive", b.Read("Assets/Plugins/Tool/Tool.dll") == "binary" && c.Read("Packages/com.other.plugin/package.json") == "{}" && c.Read("ProjectSettings/TagManager.asset") == "tags");
                    Check("Library stays private", b.Read("Library/secret.txt") == null);
                    b.Write("Assets/Player.cs", "class Player { int hp; }");
                    Check("edit from a friend reaches everyone", Until(() => a.Read("Assets/Player.cs").Contains("hp") && c.Read("Assets/Player.cs").Contains("hp"), all));
                    c.Delete("Assets/Copy1.txt");
                    Check("deletion reaches everyone", Until(() => a.Read("Assets/Copy1.txt") == null && b.Read("Assets/Copy1.txt.meta") == null, all));
                    Check("deleted file is kept in Trash", Directory.GetFiles(Path.Combine(a.State, "Trash"), "Copy1.txt", SearchOption.AllDirectories).Length == 1);
                    File.Move(a.At("Assets/Player.cs"), a.At("Assets/player.cs")); File.Move(a.At("Assets/Player.cs.meta"), a.At("Assets/player.cs.meta"));
                    Check("case-only rename works", Until(() => b.Read("Assets/player.cs") != null && b.Read("Assets/Player.cs") == null && b.Read("Assets/player.cs.meta") != null && Same(all), all));
                    a.Write("Assets/Folder/one.txt", "1"); a.Write("Assets/Folder/Sub/two.txt", "2");
                    Until(() => b.Read("Assets/Folder/Sub/two.txt.meta") != null && Same(all), all);
                    Directory.Move(a.At("Assets/Folder"), a.At("Assets/tmp~")); Directory.Move(a.At("Assets/tmp~"), a.At("Assets/folder"));
                    Check("case-only folder rename works", Until(() => b.Read("Assets/folder/Sub/two.txt") == "2" && c.Read("Assets/folder/one.txt") == "1" && Same(all), all) && b.Read("Assets/Folder/one.txt") == null);
                    Directory.CreateDirectory(a.At("Assets/Empty")); File.WriteAllText(a.At("Assets/Empty.meta"), "folderAsset: yes");
                    Check("empty folder is created", Until(() => Directory.Exists(b.At("Assets/Empty")), all));
                    Directory.Delete(a.At("Assets/Empty")); File.Delete(a.At("Assets/Empty.meta"));
                    Check("empty folder is removed", Until(() => !Directory.Exists(b.At("Assets/Empty")), all));
                    File.WriteAllText(a.At("Assets/NoMeta.txt"), "x");
                    Check("file without .meta waits", Until(() => a.Client.WaitingForMeta == 1, all) && b.Read("Assets/NoMeta.txt") == null);
                    File.WriteAllText(a.At("Assets/NoMeta.txt.meta"), "m");
                    Check("then is shared with its .meta", Until(() => b.Read("Assets/NoMeta.txt") != null && b.Read("Assets/NoMeta.txt.meta") == "m", all));
                }
            }
        }

        static void Offline()
        {
            Console.WriteLine("Offline work and conflicts");
            var h = NewHost("off-host");
            using (var a = new Side("oa", Local(h)))
            {
                foreach (var f in new[] { "Mine", "Theirs", "Both", "DelEdit" }) a.Write("Assets/" + f + ".txt", "v1");
                using (var b = new Side("ob", Local(h)))
                {
                    Check("initial sync", Until(() => Same(a, b) && b.Read("Assets/Both.txt") != null, a, b));
                    b.Dispose();
                    b.Write("Assets/Mine.txt", "offline"); b.Write("Assets/Both.txt", "from b"); b.Delete("Assets/DelEdit.txt");
                    a.Write("Assets/Theirs.txt", "v2"); a.Write("Assets/Both.txt", "from a"); a.Write("Assets/DelEdit.txt", "still used");
                    Thread.Sleep(3000);

                    // Restart the host too: it has to remember everything.
                    h.Dispose();
                    h = NewHost("off-host");
                    a.Dispose(); a.Connect(Local(h)); b.Connect(Local(h));
                    Check("both catch up after host restart", Until(() => a.Read("Assets/Mine.txt") == "offline" && b.Read("Assets/Theirs.txt") == "v2" && b.Read("Assets/Both.txt") == "from a" && Same(a, b), a, b));
                    var saved = Directory.GetFiles(b.Client.ConflictsDir, "Both.txt", SearchOption.AllDirectories);
                    Check("losing version is in Conflicts", saved.Length == 1 && File.ReadAllText(saved[0]) == "from b");
                    Check("an edit beats a deletion", b.Read("Assets/DelEdit.txt") == "still used");

                    for (var i = 0; i < 80; i++) a.Write("Assets/Many/" + i + ".txt", "f" + i);
                    Until(() => b.Read("Assets/Many/79.txt") != null && Same(a, b), a, b);
                    Directory.Delete(b.At("Assets/Many"), true);
                    Check("mass deletion is held", Until(() => b.Client.HeldDeletes > 100, a, b) && a.Read("Assets/Many/5.txt") != null);
                    b.Client.UndoDeletes();
                    Check("and can be undone", Until(() => Same(a, b) && b.Read("Assets/Many/5.txt") != null, a, b));
                    Directory.Delete(b.At("Assets/Many"), true);
                    Until(() => b.Client.HeldDeletes > 100, a, b);
                    b.Client.ConfirmDeletes();
                    Check("or confirmed", Until(() => a.Read("Assets/Many/5.txt") == null && Same(a, b), a, b));
                }
            }
            h.Dispose();
        }

        static void Join()
        {
            Console.WriteLine("Joining with an existing project");
            using (var h = NewHost("join-host"))
            using (var a = new Side("ja", Local(h)))
            {
                a.Write("Assets/Game.cs", "game");
                Until(() => a.Client.State == SyncState.Online, a);
                Thread.Sleep(2500);
                var root = Path.Combine(Temp, "jb");
                Directory.CreateDirectory(Path.Combine(root, "Assets"));
                File.WriteAllText(Path.Combine(root, "Assets", "Template.txt"), "template"); File.WriteAllText(Path.Combine(root, "Assets", "Template.txt.meta"), "m");
                File.WriteAllText(Path.Combine(root, "Assets", "Game.cs"), "other"); File.WriteAllText(Path.Combine(root, "Assets", "Game.cs.meta"), "m");
                Thread.Sleep(300);
                using (var b = new Side("jb", Local(h), false, root))
                {
                    Check("set aside: joiner matches the session", Until(() => Same(a, b) && b.Read("Assets/Game.cs") == "game", a, b));
                    Check("set aside: host is untouched", a.Read("Assets/Template.txt") == null);
                    Check("set aside: joiner's files are backed up", Directory.GetFiles(b.Client.ConflictsDir, "*", SearchOption.AllDirectories).Length == 4);
                }
            }
        }

        static void Seeding()
        {
            Console.WriteLine("Joining while the host is still uploading");
            using (var h = NewHost("seed-host"))
            {
                h.SetOwner("owner");
                using (var b = new Side("guest", Local(h), false))
                {
                    b.Write("Assets/Shared.txt", "guest"); b.Write("Assets/Mine.txt", "guest");
                    Check("guest waits", Until(() => b.Client.WaitingForOwner, b));
                    var root = Path.Combine(Temp, "owner", "Assets");
                    Directory.CreateDirectory(root);
                    for (var i = 0; i < 300; i++) { File.WriteAllText(Path.Combine(root, i + ".txt"), "o" + i); File.WriteAllText(Path.Combine(root, i + ".txt.meta"), "m" + i); }
                    File.WriteAllText(Path.Combine(root, "Shared.txt"), "owner"); File.WriteAllText(Path.Combine(root, "Shared.txt.meta"), "owner");
                    using (var a = new Side("owner", Local(h)))
                    {
                        Check("then gets exactly the owner's project", Until(() => Same(a, b) && b.Read("Assets/299.txt") != null, a, b));
                        Check("owner's files are untouched", a.Read("Assets/Shared.txt") == "owner" && a.Read("Assets/Mine.txt") == null);
                    }
                }
            }
        }

        static void Security()
        {
            Console.WriteLine("Security");
            using (var h = NewHost("port-host"))
            using (var second = new Host(Path.Combine(Temp, "port-host-2")))
            {
                var refused = false;
                try { second.Start(h.Port); } catch (IOException) { refused = true; }
                Check("hosting twice on one port is refused", refused);
            }
            using (var h = NewHost("sec-host"))
            {
                var wrong = Local(h); wrong.Secret = new byte[32];
                using (var x = new Side("sx", wrong))
                    Check("wrong secret is refused", Until(() => x.Client.LastError.Contains("invite"), x) && x.Client.State != SyncState.Online);

                using (var a = new Side("sa", Local(h)))
                using (var evil = new Link(new TcpClient("127.0.0.1", h.Port), h.Secret, false))
                {
                    evil.StartSending();
                    evil.Send("hello", new JObj { ["id"] = "evil", ["name"] = "e" });
                    evil.Send("put", new JObj { ["p"] = "../../escape.txt", ["h"] = new string('a', 64), ["b"] = "" });
                    evil.Send("get", new JObj { ["h"] = "../../../room.json", ["o"] = 0L });
                    evil.Send("put", new JObj { ["p"] = "Assets/x.txt", ["h"] = "../../x", ["b"] = "" });
                    var conflicts = 0; var leaked = false;
                    while (conflicts < 2) { var m = evil.Read(); if (m.Type == "conflict") conflicts++; if (m.Type == "blob") leaked = true; }
                    Check("escaping paths and hashes are refused", !leaked);
                }
                using (var raw = new TcpClient("127.0.0.1", h.Port))
                {
                    raw.GetStream().Write(new byte[200], 0, 200);
                    raw.ReceiveTimeout = 5000;
                    var closed = false;
                    try { var buf = new byte[4096]; while (raw.GetStream().Read(buf, 0, buf.Length) > 0) { } closed = true; } catch (IOException e) { closed = !(e.InnerException is SocketException s && s.SocketErrorCode == SocketError.TimedOut); }
                    Check("garbage connection is closed", closed);
                }
                using (var a = new Side("sb", Local(h)))
                {
                    Until(() => a.Client.State == SyncState.Online, a);
                    h.ResetSecret();
                    Check("resetting the invite removes everyone", Until(() => a.Client.State != SyncState.Online && a.Client.LastError.Contains("invite"), a));
                }
            }
        }

        static JObj Props(long n, string obj, params string[] kv)
        {
            var v = new JObj();
            for (var i = 0; i < kv.Length; i += 2) v[kv[i]] = kv[i + 1];
            return new JObj { ["n"] = n, ["s"] = "scene", ["k"] = "props", ["o"] = obj, ["c"] = "T#0", ["v"] = v };
        }

        static void LiveOps()
        {
            Console.WriteLine("Live edits");
            var h = NewHost("live-host");
            using (var a = new Side("la", Local(h)))
            using (var b = new Side("lb", Local(h)))
            {
                Until(() => a.Client.State == SyncState.Online && b.Client.State == SyncState.Online, a, b);
                a.Drain(); b.Drain();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                a.Client.Send("op", Props(1, "cube", "x", "1", "y", "1"));
                var got = new List<Message>();
                while (got.Count == 0 && watch.ElapsedMilliseconds < 5000) { got.AddRange(b.Drain().Where(m => m.Type == "op")); Thread.Sleep(1); }
                Check("edit arrives live (" + watch.ElapsedMilliseconds + " ms)", got.Count == 1 && got[0].Head.Str("a") == "la" && watch.ElapsedMilliseconds < 500);
                b.Client.Send("op", Props(1, "cube", "x", "2"));
                Thread.Sleep(200);
                a.Client.Send("op", Props(2, "cube", "y", "3"));
                a.Client.Send("op", Props(2, "cube", "y", "999"));
                Thread.Sleep(200);
                Check("late joiner gets current state, resends ignored", Journal(a) == "x=2,y=3");
                h.Dispose(); h = NewHost("live-host");
                a.Dispose(); a.Connect(Local(h)); Until(() => a.Client.State == SyncState.Online, a);
                Check("journal survives a host restart", Journal(a) == "x=2,y=3");
                a.Write("Assets/S.unity", "scene file");
                a.Client.SetSceneMeta("Assets/S.unity", new JObj { ["s"] = "scene", ["clock"] = new JObj { ["la"] = 2L }, ["alias"] = new JObj { ["n:1"] = "f:1" } });
                Until(() => { a.Client.GetProgress(out _, out _, out var up); return up == 0 && Journal(a) != "x=2,y=3"; }, a);
                Check("saving a scene clears only what it contains", Journal(a) == "x=2");
            }
            h.Dispose();
        }

        static string Journal(Side s)
        {
            s.Drain();
            s.Client.Send("journal", new JObj { ["s"] = "scene" });
            var all = new SortedDictionary<string, string>();
            var end = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < end)
            {
                foreach (var m in s.Drain())
                {
                    if (m.Type == "op") foreach (var e in m.Head.Obj("v")) all[e.Key] = (string)e.Value;
                    if (m.Type == "jend") return string.Join(",", all.Select(e => e.Key + "=" + e.Value));
                }
                Thread.Sleep(5);
            }
            return "timeout";
        }

        static void BigFile()
        {
            Console.WriteLine("Big files");
            var h = NewHost("big-host");
            using (var a = new Side("ba", Local(h)))
            using (var b = new Side("bb", Local(h)))
            {
                a.Write("Assets/Big.bin", "");
                var chunk = new byte[1 << 20]; new Random(1).NextBytes(chunk);
                using (var f = File.Create(a.At("Assets/Big.bin"))) for (var i = 0; i < 300; i++) { chunk[0] = (byte)i; chunk[1] = (byte)(i >> 8); f.Write(chunk, 0, chunk.Length); }
                var hash = ProjectPath.HashFile(a.At("Assets/Big.bin"));
                var incoming = Path.Combine(b.State, "Incoming");
                var w = System.Diagnostics.Stopwatch.StartNew();
                Until(() => Directory.GetFiles(incoming, "*.part").Any(p => new FileInfo(p).Length > 50 << 20), a, b);
                // A live edit has to overtake the download.
                a.Client.Send("op", Props(1, "cube", "x", "1"));
                var t = System.Diagnostics.Stopwatch.StartNew(); var seen = false;
                while (!seen && t.ElapsedMilliseconds < 10000) { seen = b.Drain().Any(m => m.Type == "op"); Thread.Sleep(1); }
                var mid = b.Read("Assets/Big.bin") == null;
                Check("live edit overtakes a big transfer (" + t.ElapsedMilliseconds + " ms)", seen && mid && t.ElapsedMilliseconds < 1500);
                b.Dispose();
                var partial = Directory.GetFiles(incoming, "*.part").Select(p => new FileInfo(p).Length).DefaultIfEmpty(0).Max();
                b.Connect(Local(h));
                Check("300 MB file resumes from " + (partial >> 20) + " MB and arrives intact", partial > 0 && Until(() => File.Exists(b.At("Assets/Big.bin")) && ProjectPath.HashFile(b.At("Assets/Big.bin")) == hash, a, b));
                Console.WriteLine("        took " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
            }
            h.Dispose();
        }

        static void ManyFiles()
        {
            Console.WriteLine("Many files");
            var h = NewHost("many-host");
            using (var a = new Side("ma", Local(h)))
            {
                for (var i = 0; i < 10000; i++) { File.WriteAllText(a.At("Assets/" + i + ".txt"), "file " + i); File.WriteAllText(a.At("Assets/" + i + ".txt.meta"), "meta " + i); }
                using (var b = new Side("mb", Local(h)))
                {
                    var w = System.Diagnostics.Stopwatch.StartNew();
                    Check("20,000 files in one folder arrive", Until(() => b.Client.State == SyncState.Online && Directory.GetFiles(b.At("Assets")).Length == 20000, a, b));
                    Console.WriteLine("        took " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
                    w.Restart();
                    a.Write("Assets/500.txt", "changed");
                    Check("a change among them arrives quickly", Until(() => b.Read("Assets/500.txt") == "changed", a, b) && w.Elapsed.TotalSeconds < 6);
                    Console.WriteLine("        took " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
                }
            }
            h.Dispose();
        }

        static void Chaos()
        {
            Console.WriteLine("Chaos: random edits, disconnects and conflicts from four people");
            using (var h = NewHost("chaos-host"))
            {
                var sides = Enumerable.Range(0, 4).Select(i => new Side("c" + i, Local(h))).ToArray();
                var r = new Random(7);
                Until(() => sides.All(s => s.Client.State == SyncState.Online), sides);
                for (var i = 0; i < 400; i++)
                {
                    var s = sides[r.Next(4)];
                    var p = "Assets/D" + r.Next(3) + "/f" + r.Next(12) + ".txt";
                    try
                    {
                        if (r.Next(4) == 0) { if (File.Exists(s.At(p))) s.Delete(p); }
                        else s.Write(p, "v" + r.Next(1000000));
                    }
                    catch (IOException) { }
                    if (r.Next(60) == 0) { s.Dispose(); s.Connect(Local(h)); }
                    foreach (var x in sides) x.Client.Apply();
                    Thread.Sleep(r.Next(30));
                }
                var stable = 0;
                Check("everyone ends up identical", Until(() => { stable = Same(sides) ? stable + 1 : 0; return stable > 100; }, sides));
                Check("and there is something to compare (" + sides[0].Snapshot().Count + " files)", sides[0].Snapshot().Count > 5);
                foreach (var s in sides) s.Dispose();
            }
        }
    }
}
