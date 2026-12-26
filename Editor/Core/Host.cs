using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace Jamroom
{
    /// <summary>
    /// The authority for a session. It keeps one ordered copy of every shared file (content-addressed on disk)
    /// plus a journal of live scene edits made since each scene was last saved. Runs inside the host's editor
    /// or as the standalone server; both use this same class.
    /// </summary>
    public sealed class Host : IDisposable
    {
        sealed class Peer
        {
            public Link Link;
            public string Id, Name;
        }

        struct Entry { public string Hash; public long Size; }

        sealed class Upload
        {
            public Peer From;
            public readonly List<KeyValuePair<Peer, JObj>> Waiting = new List<KeyValuePair<Peer, JObj>>();
        }

        sealed class SceneState
        {
            public List<JObj> Ops = new List<JObj>();
            public JObj Alias = new JObj();
        }

        static readonly TimeSpan KeepOldVersions = TimeSpan.FromDays(7);

        readonly string dir;
        readonly object gate = new object();
        readonly Dictionary<string, Entry> files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        readonly Dictionary<string, SceneState> scenes = new Dictionary<string, SceneState>();
        readonly Dictionary<string, Upload> uploads = new Dictionary<string, Upload>();
        readonly Dictionary<string, long> lastOp = new Dictionary<string, long>();
        readonly List<Peer> peers = new List<Peer>();
        readonly Action<string> log;
        TcpListener listener;
        StreamWriter fileLog;
        Timer timer;
        bool journalDirty;
        int pendingLogins;
        volatile bool stopped, seeded;

        /// <summary>
        /// Whoever fills a new room. Everyone else waits until that is done, because a half-uploaded project looks
        /// the same as one where files were deleted. When the host does not name anyone, the first peer takes the role,
        /// and passes it on if they leave without uploading anything.
        /// </summary>
        public void SetOwner(string peerId)
        {
            ownerId = peerId;
            ownerFixed = true;
        }
        string ownerId = "";
        bool ownerFixed;

        public string RoomId { get; private set; }
        public byte[] Secret { get; private set; }
        public int Port { get; private set; }

        public Host(string directory, Action<string> logger = null)
        {
            dir = directory;
            log = logger ?? (_ => { });
            Directory.CreateDirectory(Path.Combine(dir, "blobs"));
            Directory.CreateDirectory(Path.Combine(dir, "incoming"));
            LoadRoom();
            LoadFiles();
            LoadJournal();
        }

        // ---------- Persistence ----------

        string RoomFile => Path.Combine(dir, "room.json");
        string LogFile => Path.Combine(dir, "files.log");
        string JournalFile => Path.Combine(dir, "journal.json");
        string BlobPath(string hash) => Path.Combine(dir, "blobs", hash.Substring(0, 2), hash);
        string PartPath(string hash) => Path.Combine(dir, "incoming", hash);

        void LoadRoom()
        {
            if (File.Exists(RoomFile))
            {
                var o = Json.ParseObject(File.ReadAllText(RoomFile));
                RoomId = o.Str("id");
                Secret = Convert.FromBase64String(o.Str("secret"));
                seeded = o.Bool("seeded");
                ownerId = o.Str("owner");
                return;
            }
            RoomId = ProjectPath.Hex(ProjectPath.RandomBytes(16));
            Secret = ProjectPath.RandomBytes(32);
            SaveRoom();
        }

        void SaveRoom() => ProjectPath.WriteAtomic(RoomFile,
            Json.Write(new JObj { ["id"] = RoomId, ["secret"] = Convert.ToBase64String(Secret), ["seeded"] = seeded, ["owner"] = ownerId }));

        void LoadFiles()
        {
            if (File.Exists(LogFile))
            {
                foreach (var line in File.ReadAllLines(LogFile))
                {
                    JObj o;
                    try { o = Json.ParseObject(line); }
                    catch (FormatException) { continue; } // A torn final line after a crash.
                    var hash = o.Str("h");
                    if (hash == "") files.Remove(o.Str("p"));
                    else files[o.Str("p")] = new Entry { Hash = hash, Size = o.Long("z") };
                }
            }
            var missing = new List<string>();
            foreach (var f in files)
                if (!File.Exists(BlobPath(f.Value.Hash))) missing.Add(f.Key);
            foreach (var m in missing) files.Remove(m);

            var lines = new List<string>();
            foreach (var f in files) lines.Add(LogLine(f.Key, f.Value.Hash, f.Value.Size));
            ProjectPath.WriteAtomic(LogFile, lines.Count == 0 ? "" : string.Join("\n", lines) + "\n");
            fileLog = new StreamWriter(new FileStream(LogFile, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        }

        static string LogLine(string path, string hash, long size) => Json.Write(new JObj { ["p"] = path, ["h"] = hash, ["z"] = size });

        void LoadJournal()
        {
            if (!File.Exists(JournalFile)) return;
            try
            {
                var o = Json.ParseObject(File.ReadAllText(JournalFile));
                foreach (var l in o.Obj("last")) lastOp[l.Key] = (long)l.Value;
                foreach (var s in o.Obj("scenes"))
                {
                    var state = new SceneState { Alias = ((JObj)s.Value).Obj("alias") };
                    foreach (var op in ((JObj)s.Value).List("ops")) state.Ops.Add((JObj)op);
                    scenes[s.Key] = state;
                }
            }
            catch (FormatException) { log("The live edit journal was unreadable and has been reset."); }
        }

        void SaveJournal()
        {
            string text;
            lock (gate)
            {
                if (!journalDirty) return;
                journalDirty = false;
                var all = new JObj();
                foreach (var s in scenes) all[s.Key] = new JObj { ["ops"] = s.Value.Ops, ["alias"] = s.Value.Alias };
                text = Json.Write(new JObj { ["last"] = lastOp, ["scenes"] = all });
            }
            lock (JournalFileGate) ProjectPath.WriteAtomic(JournalFile, text);
        }
        readonly object JournalFileGate = new object();

        void CollectGarbage()
        {
            var live = new HashSet<string>();
            lock (gate) foreach (var f in files) live.Add(f.Value.Hash);
            foreach (var blob in Directory.GetFiles(Path.Combine(dir, "blobs"), "*", SearchOption.AllDirectories))
            {
                if (live.Contains(Path.GetFileName(blob)) || DateTime.UtcNow - File.GetLastWriteTimeUtc(blob) < KeepOldVersions) continue;
                lock (gate)
                {
                    var used = false;
                    foreach (var f in files) if (f.Value.Hash == Path.GetFileName(blob)) { used = true; break; }
                    if (!used) File.Delete(blob);
                }
            }
        }

        // ---------- Lifetime ----------

        public void Start(int port)
        {
            // The option below makes some systems accept a second listener on a busy port, and then guests end up at
            // whichever program the system picks.
            if (port != 0 && SomeoneListens(port)) throw new IOException("Port " + port + " is already in use. If another project is being hosted on this computer, pick a different port.");
            listener = new TcpListener(IPAddress.Any, port);
            // Lets the host rebind right after a script reload. On Windows the option would allow port sharing instead.
            if (Path.DirectorySeparatorChar == '/') listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            new Thread(AcceptLoop) { IsBackground = true, Name = "Jamroom host" }.Start();
            timer = new Timer(_ =>
            {
                try { SaveJournal(); } catch (IOException e) { log(e.Message); }
            }, null, 2000, 2000);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { CollectGarbage(); } catch (Exception e) { log("Cleanup skipped: " + e.Message); }
            });
        }

        static bool SomeoneListens(int port)
        {
            using (var probe = new TcpClient())
            {
                try
                {
                    var attempt = probe.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!attempt.AsyncWaitHandle.WaitOne(500)) return false;
                    probe.EndConnect(attempt);
                    return true;
                }
                catch (SocketException) { return false; }
            }
        }

        public void Dispose()
        {
            if (stopped) return;
            stopped = true;
            timer?.Dispose();
            listener?.Stop();
            lock (gate)
            {
                foreach (var p in peers) p.Link.Dispose();
                peers.Clear();
                fileLog.Dispose();
            }
            SaveJournal();
        }

        /// <summary>Replaces the secret, which invalidates every invite, and disconnects everyone.</summary>
        public void ResetSecret()
        {
            lock (gate)
            {
                Secret = ProjectPath.RandomBytes(32);
                SaveRoom();
                foreach (var p in peers) p.Link.Dispose();
            }
        }

        public Invite CreateInvite(IEnumerable<string> addresses) => new Invite
        {
            Addresses = new List<string>(addresses), Port = Port, Secret = Secret, Room = RoomId
        };

        void AcceptLoop()
        {
            while (!stopped)
            {
                TcpClient tcp;
                try { tcp = listener.AcceptTcpClient(); }
                catch (Exception) { if (stopped) return; Thread.Sleep(100); continue; }
                if (Interlocked.Increment(ref pendingLogins) > 32)
                {
                    Interlocked.Decrement(ref pendingLogins);
                    tcp.Close();
                    continue;
                }
                new Thread(() => Serve(tcp)) { IsBackground = true, Name = "Jamroom peer" }.Start();
            }
        }

        void Serve(TcpClient tcp)
        {
            Link link = null;
            Peer peer = null;
            var pending = true;
            try
            {
                link = new Link(tcp, Secret, true);
                var hello = link.Read();
                Interlocked.Decrement(ref pendingLogins);
                pending = false;
                if (hello.Type != "hello") return;
                peer = new Peer { Link = link, Id = Clip(hello.Head.Str("id"), 64), Name = Clip(hello.Head.Str("name", "Someone"), 40) };
                if (peer.Id == "") return;
                link.StartSending();
                if (!WaitForSeed(peer)) return;
                Welcome(peer);
                while (!stopped) Handle(peer, link.Read());
            }
            catch (Exception e)
            {
                if (peer == null && !stopped) log("Rejected a connection: " + e.Message);
                else if (!(e is IOException) && !(e is ObjectDisposedException) && !stopped) log(peer.Name + " was disconnected: " + e.Message);
            }
            finally
            {
                if (pending) Interlocked.Decrement(ref pendingLogins);
                link?.Dispose();
                tcp.Close();
                if (peer != null) Leave(peer);
            }
        }

        bool WaitForSeed(Peer peer)
        {
            for (var told = false; !stopped && !peer.Link.Closed; Thread.Sleep(100))
            {
                lock (gate)
                {
                    if (!seeded && !ownerFixed && files.Count == 0 && !peers.Exists(p => p.Id == ownerId))
                    {
                        ownerId = peer.Id;
                        SaveRoom();
                    }
                    if (seeded || ownerId == peer.Id) return true;
                }
                if (!told) peer.Link.Send("wait");
                told = true;
            }
            return false;
        }

        static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

        void Welcome(Peer peer)
        {
            lock (gate)
            {
                foreach (var old in peers) if (old.Id == peer.Id) old.Link.Dispose();
                var list = new List<object>();
                foreach (var p in peers) if (p.Id != peer.Id) list.Add(new JObj { ["id"] = p.Id, ["name"] = p.Name });
                peer.Link.Send("welcome", new JObj { ["room"] = RoomId, ["peers"] = list, ["count"] = files.Count });

                var page = new List<object>();
                foreach (var f in files)
                {
                    page.Add(new JObj { ["p"] = f.Key, ["h"] = f.Value.Hash, ["z"] = f.Value.Size });
                    if (page.Count < 2000) continue;
                    peer.Link.Send("files", new JObj { ["f"] = page });
                    page = new List<object>();
                }
                peer.Link.Send("files", new JObj { ["f"] = page, ["end"] = true });
                peers.Add(peer);
                Broadcast(peer, "join", new JObj { ["id"] = peer.Id, ["name"] = peer.Name });
            }
            log(peer.Name + " joined");
        }

        void Leave(Peer peer)
        {
            lock (gate)
            {
                if (!peers.Remove(peer)) return;
                foreach (var u in new List<KeyValuePair<string, Upload>>(uploads))
                {
                    u.Value.Waiting.RemoveAll(w => w.Key == peer);
                    if (u.Value.From != peer) continue;
                    if (u.Value.Waiting.Count == 0) uploads.Remove(u.Key);
                    else
                    {
                        u.Value.From = u.Value.Waiting[0].Key;
                        AskFor(u.Value.From, u.Key);
                    }
                }
                // A quick reconnect replaces the old connection, so nobody actually left.
                if (!peers.Exists(p => p.Id == peer.Id)) Broadcast(peer, "leave", new JObj { ["id"] = peer.Id });
            }
            log(peer.Name + " left");
        }

        void Broadcast(Peer except, string type, JObj head)
        {
            // Copied because each link serializes on its own thread.
            foreach (var p in peers)
                if (p != except) p.Link.Send(type, Copy(head));
        }

        static JObj Copy(JObj o)
        {
            var c = new JObj();
            foreach (var e in o) c[e.Key] = e.Value;
            return c;
        }

        // ---------- Messages ----------

        void Handle(Peer peer, Message m)
        {
            switch (m.Type)
            {
                case "put": lock (gate) Put(peer, m.Head); break;
                case "blob": ReceiveBlob(peer, m); break;
                case "gone": lock (gate) FailUpload(m.Head.Str("h")); break;
                case "get":
                    if (ProjectPath.IsHash(m.Head.Str("h")))
                        peer.Link.SendBulk(Link.FileChunks(BlobPath(m.Head.Str("h")), m.Head.Str("h"), Math.Max(0, m.Head.Long("o"))));
                    break;
                case "op": lock (gate) Op(peer, m.Head); break;
                case "seeded":
                    lock (gate)
                    {
                        if (seeded || peer.Id != ownerId) break;
                        seeded = true;
                        SaveRoom();
                    }
                    break;
                case "journal": lock (gate) SendJournal(peer, m.Head.Str("s"), m.Head.Long("r")); break;
                case "presence":
                    m.Head["id"] = peer.Id;
                    lock (gate) Broadcast(peer, "presence", m.Head);
                    break;
            }
        }

        void Put(Peer peer, JObj put)
        {
            string path = put.Str("p"), hash = put.Str("h"), basis = put.Str("b");
            if (!ProjectPath.IsShared(path) || (hash != "" && !ProjectPath.IsHash(hash)))
            {
                peer.Link.Send("conflict", new JObj { ["p"] = path, ["h"] = hash });
                return;
            }
            var current = files.TryGetValue(path, out var entry) ? entry.Hash : "";
            if (current != hash)
            {
                if (current != basis)
                {
                    peer.Link.Send("conflict", new JObj { ["p"] = path, ["h"] = hash });
                    return;
                }
                long size = 0;
                if (hash != "")
                {
                    if (!File.Exists(BlobPath(hash))) { RequestUpload(peer, put, hash); return; }
                    size = new FileInfo(BlobPath(hash)).Length;
                }
                fileLog.WriteLine(LogLine(path, hash, size));
                // An outdated version starts its seven day clock when it is replaced, not when it was uploaded.
                if (current != "" && File.Exists(BlobPath(current))) File.SetLastWriteTimeUtc(BlobPath(current), DateTime.UtcNow);
                if (hash == "") files.Remove(path);
                else files[path] = new Entry { Hash = hash, Size = size };

                var changed = new JObj { ["p"] = path, ["h"] = hash, ["z"] = size, ["by"] = peer.Id };
                if (put.Obj("scene") != null) changed["scene"] = put.Obj("scene");
                Broadcast(peer, "changed", changed);
            }
            if (put.Obj("scene") != null) SceneSaved(put.Obj("scene"));
            peer.Link.Send("ok", new JObj { ["p"] = path, ["h"] = hash });
        }

        void RequestUpload(Peer peer, JObj put, string hash)
        {
            if (!uploads.TryGetValue(hash, out var upload))
            {
                uploads[hash] = upload = new Upload { From = peer };
                AskFor(peer, hash);
            }
            upload.Waiting.Add(new KeyValuePair<Peer, JObj>(peer, put));
        }

        void AskFor(Peer peer, string hash)
        {
            var part = new FileInfo(PartPath(hash));
            peer.Link.Send("need", new JObj { ["h"] = hash, ["o"] = part.Exists ? part.Length : 0L });
        }

        void ReceiveBlob(Peer peer, Message m)
        {
            var hash = m.Head.Str("h");
            lock (gate)
                if (!uploads.TryGetValue(hash, out var u) || u.From != peer) return;

            var part = PartPath(hash);
            using (var f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write))
            {
                if (m.Head.Long("o") != f.Length) return;
                f.Position = f.Length;
                f.Write(m.Body, 0, m.Body.Length);
            }
            if (!m.Head.Bool("last")) return;

            var genuine = ProjectPath.HashFile(part) == hash;
            lock (gate)
            {
                if (!genuine)
                {
                    // The file was edited while it was being sent. The sender will offer the newer version.
                    File.Delete(part);
                    FailUpload(hash);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(BlobPath(hash)));
                if (File.Exists(BlobPath(hash))) File.Delete(part);
                else File.Move(part, BlobPath(hash));
                if (!uploads.TryGetValue(hash, out var upload)) return;
                uploads.Remove(hash);
                foreach (var w in upload.Waiting) Put(w.Key, w.Value);
            }
        }

        void FailUpload(string hash)
        {
            if (!uploads.TryGetValue(hash, out var upload)) return;
            uploads.Remove(hash);
            foreach (var w in upload.Waiting) w.Key.Link.Send("retry", new JObj { ["p"] = w.Value.Str("p"), ["h"] = hash });
        }

        // ---------- Live scene edits ----------

        SceneState Scene(string id)
        {
            if (!scenes.TryGetValue(id, out var s)) scenes[id] = s = new SceneState();
            return s;
        }

        void Op(Peer peer, JObj op)
        {
            var n = op.Long("n");
            peer.Link.Send("oack", new JObj { ["n"] = n });
            if (lastOp.TryGetValue(peer.Id, out var last) && n <= last) return; // Resent after a reconnect.
            lastOp[peer.Id] = n;
            op["a"] = peer.Id;
            Broadcast(peer, "op", op);
            Coalesce(Scene(op.Str("s")).Ops, op);
            journalDirty = true;
        }

        /// <summary>Drops whatever the new op overwrites, so the journal holds state instead of history.</summary>
        static void Coalesce(List<JObj> ops, JObj op)
        {
            var kind = op.Str("k");
            if (kind == "props")
            {
                var props = op.Obj("v");
                if (props != null)
                {
                    ops.RemoveAll(old =>
                    {
                        if (old.Str("k") != "props" || old.Str("o") != op.Str("o") || old.Str("c") != op.Str("c")) return false;
                        var v = old.Obj("v");
                        if (v == null) return true;
                        // Replaced instead of edited: the old dictionary may still be waiting in a send queue.
                        var rest = new JObj();
                        foreach (var e in v) if (!props.ContainsKey(e.Key)) rest[e.Key] = e.Value;
                        old["v"] = rest;
                        return rest.Count == 0;
                    });
                }
            }
            else if (kind == "move" || kind == "struct" || kind == "order")
            {
                ops.RemoveAll(old => old.Str("k") == kind && old.Str("o") == op.Str("o"));
            }
            ops.Add(Copy(op));
        }

        void SceneSaved(JObj meta)
        {
            var scene = Scene(meta.Str("s"));
            var clock = meta.Obj("clock") ?? new JObj();
            scene.Ops.RemoveAll(op => op.Long("n") <= clock.Long(op.Str("a"), -1));
            foreach (var a in meta.Obj("alias") ?? new JObj()) scene.Alias[a.Key] = a.Value;
            journalDirty = true;
        }

        void SendJournal(Peer peer, string sceneId, long request)
        {
            var scene = Scene(sceneId);
            peer.Link.Send("jbegin", new JObj { ["s"] = sceneId, ["r"] = request, ["alias"] = Copy(scene.Alias) });
            foreach (var op in scene.Ops)
            {
                var c = Copy(op);
                c["j"] = request;
                peer.Link.Send("op", c);
            }
            peer.Link.Send("jend", new JObj { ["s"] = sceneId, ["r"] = request });
        }
    }
}
