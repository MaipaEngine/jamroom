using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace Jamroom
{
    public enum SyncState { Offline, Connecting, Syncing, Online }

    /// <summary>
    /// Keeps one project folder equal to the session. It compares three versions of every file: what is on disk,
    /// what the host has, and the last version both agreed on. That is enough to tell "I changed it" from
    /// "they changed it" even after working offline. When both changed, the host's version wins and the local one
    /// is copied to the Conflicts folder first.
    ///
    /// Networking and hashing run on background threads. Files are only written inside <see cref="Apply"/>.
    /// </summary>
    public sealed class SyncClient : IDisposable
    {
        struct Stat { public long Time, Size; public string Hash; }
        struct Want { public string Hash; public DateTime Since; }

        readonly string root, stateDir, name;
        readonly Invite invite;
        readonly bool shareLocalOnly;
        readonly object gate = new object();
        readonly Dictionary<string, string> agreed = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, string> remote = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, string> inflight = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, Want> wants = new Dictionary<string, Want>(StringComparer.Ordinal);
        readonly Dictionary<string, long> sizes = new Dictionary<string, long>();
        readonly Dictionary<string, JObj> sceneMeta = new Dictionary<string, JObj>(StringComparer.Ordinal);
        readonly Dictionary<string, JObj> inflightMeta = new Dictionary<string, JObj>(StringComparer.Ordinal);
        readonly HashSet<string> fetching = new HashSet<string>();
        readonly HashSet<string> discard = new HashSet<string>(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, Stat> stats = new ConcurrentDictionary<string, Stat>(StringComparer.Ordinal);
        readonly AutoResetEvent kick = new AutoResetEvent(false);
        Link link;
        bool firstJoin, seededSent, agreedDirty, allowMassDelete, firstBatch = true;
        volatile bool manifestReady, stopped;

        /// <summary>Live edit and presence messages for the main thread, in the order the host sent them.</summary>
        public readonly ConcurrentQueue<Message> Inbox = new ConcurrentQueue<Message>();
        public readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();

        public string PeerId { get; }
        public volatile SyncState State = SyncState.Offline;
        public volatile string LastError = "";
        /// <summary>The project is still being uploaded to a new room by somebody else.</summary>
        public volatile bool WaitingForOwner;
        /// <summary>Files Unity has not imported yet, so they have no .meta and cannot be shared safely.</summary>
        public volatile int WaitingForMeta;
        /// <summary>Set when most of the project disappeared at once. Nothing is deleted for others until confirmed.</summary>
        public volatile int HeldDeletes;

        public string ConflictsDir => Path.Combine(stateDir, "Conflicts");
        string TrashDir => Path.Combine(stateDir, "Trash");
        string IncomingDir => Path.Combine(stateDir, "Incoming");
        string StateFile => Path.Combine(stateDir, "state.json");

        public SyncClient(string projectRoot, string stateDirectory, Invite invitation, string displayName, string peerId, bool shareLocalOnlyFiles)
        {
            root = Path.GetFullPath(projectRoot);
            stateDir = stateDirectory;
            invite = invitation;
            name = displayName;
            PeerId = peerId;
            shareLocalOnly = shareLocalOnlyFiles;
            Directory.CreateDirectory(IncomingDir);
        }

        /// <summary>True if this project has synced with the invite's room before.</summary>
        public static bool KnowsRoom(string stateDirectory, Invite invitation)
        {
            try
            {
                var f = Path.Combine(stateDirectory, "state.json");
                return File.Exists(f) && Json.ParseObject(File.ReadAllText(f)).Str("room") == invitation.Room;
            }
            catch (FormatException) { return false; }
        }

        public void Start()
        {
            new Thread(ConnectLoop) { IsBackground = true, Name = "Jamroom client" }.Start();
            new Thread(ScanLoop) { IsBackground = true, Name = "Jamroom scan" }.Start();
        }

        public void Dispose()
        {
            if (stopped) return;
            stopped = true;
            kick.Set();
            link?.Dispose();
            SaveAgreed();
        }

        /// <summary>Asks for a scan right now instead of at the next interval.</summary>
        public void Kick() => kick.Set();

        /// <summary>Gives the last changes a moment to reach the host. Anything left is sent next time.</summary>
        public void WaitUntilSent(int milliseconds)
        {
            var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
            Thread.Sleep(200); // Files younger than this are not picked up yet.
            Kick();
            Thread.Sleep(200);
            while (DateTime.UtcNow < end && link != null)
            {
                lock (gate) if (inflight.Count == 0 && sceneMeta.Count == 0) return;
                Thread.Sleep(20);
            }
        }

        public bool Send(string type, JObj head)
        {
            var l = link;
            if (l == null || l.Closed || State < SyncState.Syncing) return false;
            l.Send(type, head);
            return true;
        }

        /// <summary>Attaches live-edit bookkeeping to the next upload of a scene that was just saved.</summary>
        public void SetSceneMeta(string path, JObj meta)
        {
            lock (gate)
            {
                sceneMeta[path] = meta;
                agreedDirty = true;
            }
            Kick();
        }

        public void GetProgress(out int files, out long bytesLeft, out int uploads)
        {
            lock (gate)
            {
                files = wants.Count;
                uploads = inflight.Count;
                bytesLeft = 0;
                foreach (var h in fetching) if (sizes.TryGetValue(h, out var z)) bytesLeft += z;
            }
        }

        // ---------- Connection ----------

        void ConnectLoop()
        {
            var wait = 500;
            while (!stopped)
            {
                State = SyncState.Connecting;
                var reached = false;
                try
                {
                    using (var l = new Link(Dial(), invite.Secret, false))
                    {
                        link = l;
                        l.StartSending();
                        l.Send("hello", new JObj { ["id"] = PeerId, ["name"] = name });
                        while (!stopped)
                        {
                            Message m;
                            try { m = l.Read(); }
                            catch (Exception) when (!reached && !stopped)
                            {
                                throw new IOException("The host closed the connection. The invite code may be out of date.");
                            }
                            reached = true;
                            wait = 500;
                            LastError = "";
                            Handle(l, m);
                        }
                    }
                }
                catch (Exception e)
                {
                    if (!stopped) LastError = e.Message;
                }
                finally
                {
                    link = null;
                    WaitingForOwner = false;
                    manifestReady = false;
                    State = SyncState.Offline;
                    lock (gate)
                    {
                        inflight.Clear();
                        fetching.Clear();
                        wants.Clear();
                    }
                    if (reached && !stopped) Inbox.Enqueue(new Message { Type = "disconnected", Head = new JObj() });
                }
                if (stopped) return;
                Thread.Sleep(wait);
                wait = Math.Min(wait * 2, 8000);
            }
        }

        TcpClient Dial()
        {
            Exception last = null;
            foreach (var address in invite.Addresses)
            {
                if (stopped) break;
                var tcp = new TcpClient();
                try
                {
                    var attempt = tcp.BeginConnect(address, invite.Port, null, null);
                    if (!attempt.AsyncWaitHandle.WaitOne(3000)) throw new IOException("No answer from " + address);
                    tcp.EndConnect(attempt);
                    return tcp;
                }
                catch (Exception e)
                {
                    tcp.Close();
                    last = e;
                }
            }
            throw new IOException("Could not reach the host. " + (last == null ? "" : last.Message));
        }

        void Handle(Link l, Message m)
        {
            switch (m.Type)
            {
                case "wait": WaitingForOwner = true; break;
                case "welcome":
                    WaitingForOwner = false;
                    seededSent = false;
                    lock (gate)
                    {
                        remote.Clear();
                        LoadAgreed(m.Head.Str("room"), m.Head.Long("count"));
                    }
                    State = SyncState.Syncing;
                    Inbox.Enqueue(m);
                    break;
                case "files":
                    lock (gate)
                        foreach (JObj f in m.Head.List("f"))
                            if (ProjectPath.IsShared(f.Str("p")) && ProjectPath.IsHash(f.Str("h")))
                            {
                                remote[f.Str("p")] = f.Str("h");
                                sizes[f.Str("h")] = f.Long("z");
                            }
                    if (!m.Head.Bool("end")) break;
                    manifestReady = true;
                    Kick();
                    break;
                case "changed": Changed(m.Head); break;
                case "ok":
                    lock (gate)
                    {
                        var p = m.Head.Str("p");
                        Put(remote, p, m.Head.Str("h"));
                        Agree(p, m.Head.Str("h"));
                        inflight.Remove(p);
                        if (inflightMeta.TryGetValue(p, out var arrived))
                        {
                            inflightMeta.Remove(p);
                            if (sceneMeta.TryGetValue(p, out var latest) && ReferenceEquals(latest, arrived)) sceneMeta.Remove(p);
                            agreedDirty = true;
                        }
                    }
                    Kick();
                    break;
                case "conflict":
                case "retry":
                    lock (gate) inflight.Remove(m.Head.Str("p"));
                    Kick();
                    break;
                case "need": Upload(l, m.Head); break;
                case "blob": ReceiveBlob(l, m); break;
                case "gone":
                    lock (gate) fetching.Remove(m.Head.Str("h"));
                    break;
                default: Inbox.Enqueue(m); break;
            }
        }

        void Changed(JObj head)
        {
            string path = head.Str("p"), hash = head.Str("h");
            if (!ProjectPath.IsShared(path) || (hash != "" && !ProjectPath.IsHash(hash))) return;
            var local = LocalHash(path);
            lock (gate)
            {
                Put(remote, path, hash);
                if (hash != "") sizes[hash] = head.Long("z");
                if (local != null && manifestReady) Reconcile(path, local);
            }
            if (local == null) Kick();
            if (head.Obj("scene") != null) Inbox.Enqueue(new Message { Type = "saved", Head = head.Obj("scene") });
        }

        void Upload(Link l, JObj head)
        {
            var hash = head.Str("h");
            string path = null;
            lock (gate)
                foreach (var f in inflight)
                    if (f.Value == hash) { path = f.Key; break; }
            if (path == null) l.Send("gone", new JObj { ["h"] = hash });
            else l.SendBulk(Link.FileChunks(ProjectPath.Absolute(root, path), hash, head.Long("o")));
        }

        void ReceiveBlob(Link l, Message m)
        {
            var hash = m.Head.Str("h");
            lock (gate) if (!fetching.Contains(hash)) return;
            var part = Path.Combine(IncomingDir, hash + ".part");
            using (var f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write))
            {
                if (m.Head.Long("o") != f.Length) return;
                f.Position = f.Length;
                f.Write(m.Body, 0, m.Body.Length);
            }
            if (!m.Head.Bool("last")) return;
            if (ProjectPath.HashFile(part) != hash)
            {
                File.Delete(part);
                l.Send("get", new JObj { ["h"] = hash, ["o"] = 0L });
                return;
            }
            lock (gate)
            {
                ProjectPath.MoveOver(part, Path.Combine(IncomingDir, hash));
                fetching.Remove(hash);
            }
        }

        // ---------- Agreed versions ----------

        void LoadAgreed(string room, long remoteCount)
        {
            JObj saved = null;
            try { if (File.Exists(StateFile)) saved = Json.ParseObject(File.ReadAllText(StateFile)); }
            catch (FormatException) { }
            if (agreed.Count == 0 && saved != null && saved.Str("room") == room)
            {
                foreach (var f in saved.Obj("files")) agreed[f.Key] = (string)f.Value;
                foreach (var d in saved.List("discard")) discard.Add((string)d);
                foreach (var m in saved.Obj("scenes") ?? new JObj()) if (!sceneMeta.ContainsKey(m.Key)) sceneMeta[m.Key] = (JObj)m.Value;
            }
            // An empty room has nothing to say about our files. Without this, a wiped host would look like
            // somebody deleted the whole project.
            if (remoteCount == 0) agreed.Clear();
            firstJoin = agreed.Count == 0;
            roomId = room;
            agreedDirty = true;
        }
        string roomId = "";

        void SaveAgreed()
        {
            string text;
            lock (gate)
            {
                if (!agreedDirty || roomId == "") return;
                agreedDirty = false;
                text = Json.Write(new JObj { ["room"] = roomId, ["files"] = agreed, ["discard"] = discard, ["scenes"] = sceneMeta });
            }
            lock (saveGate) ProjectPath.WriteAtomic(StateFile, text);
        }
        readonly object saveGate = new object();

        static void Put(Dictionary<string, string> map, string path, string hash)
        {
            if (hash == "") map.Remove(path);
            else map[path] = hash;
        }

        static string Get(Dictionary<string, string> map, string path) => map.TryGetValue(path, out var h) ? h : "";

        void Agree(string path, string hash)
        {
            if (Get(agreed, path) == hash) return;
            Put(agreed, path, hash);
            agreedDirty = true;
        }

        // ---------- Scanning ----------

        void ScanLoop()
        {
            var pause = 1500;
            while (!stopped)
            {
                kick.WaitOne(pause);
                if (stopped) return;
                if (!manifestReady) continue;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    pause = Scan() ? Math.Max(1500, (int)Math.Min(20000, watch.ElapsedMilliseconds * 5)) : 300;
                    SaveAgreed();
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    pause = 1000; // Usually a file that moved while we were looking at it.
                }
            }
        }

        /// <summary>Returns false when a file was still being written and should be looked at again soon.</summary>
        bool Scan()
        {
            // A missing Assets folder means an unplugged drive or a moved project, not a deleted one.
            if (!Directory.Exists(Path.Combine(root, "Assets"))) return true;
            var local = new Dictionary<string, string>(StringComparer.Ordinal);
            var settled = true;
            foreach (var path in ProjectPath.Enumerate(root))
            {
                if (stopped || !manifestReady) return true;
                var hash = LocalHash(path, true);
                if (hash == null) settled = false;
                local[path] = hash;
            }

            lock (gate)
            {
                if (!manifestReady) return true;
                if (firstJoin)
                {
                    firstJoin = false;
                    if (!shareLocalOnly && remote.Count > 0)
                        foreach (var path in local.Keys)
                            if (!remote.ContainsKey(path)) discard.Add(path);
                    agreedDirty = true;
                }

                var gone = new HashSet<string>(StringComparer.Ordinal);
                foreach (var a in agreed)
                    if (!local.ContainsKey(a.Key) && Get(remote, a.Key) == a.Value) gone.Add(a.Key);
                var hold = !allowMassDelete && gone.Count > 50 && gone.Count > agreed.Count / 2;
                HeldDeletes = hold ? gone.Count : 0;
                if (!hold) allowMassDelete = false;

                var waiting = 0;
                // Deletions first, so a rename that only changes case cannot delete the new file.
                var known = new HashSet<string>(agreed.Keys, StringComparer.Ordinal);
                known.UnionWith(remote.Keys);
                foreach (var path in known)
                    if (!local.ContainsKey(path) && !(hold && gone.Contains(path))) Reconcile(path, "");
                foreach (var f in local)
                    if (f.Value != null && !Reconcile(f.Key, f.Value)) waiting++;
                WaitingForMeta = waiting;
                if (settled && waiting == 0 && inflight.Count == 0 && wants.Count == 0 && !seededSent)
                {
                    seededSent = true;
                    link?.Send("seeded");
                }
                if (State == SyncState.Syncing && wants.Count == 0) State = SyncState.Online;
            }
            return settled;
        }

        public void ConfirmDeletes() { allowMassDelete = true; Kick(); }

        public void UndoDeletes()
        {
            lock (gate)
                foreach (var path in new List<string>(agreed.Keys))
                    if (!File.Exists(ProjectPath.Absolute(root, path))) Agree(path, "");
            Kick();
        }

        /// <summary>The hash of a file on disk, "" if it does not exist, or null while it is still being written.</summary>
        string LocalHash(string path, bool listed = false)
        {
            var info = new FileInfo(ProjectPath.Absolute(root, path));
            if (!info.Exists || !listed && !ProjectPath.ExistsExact(root, path)) { stats.TryRemove(path, out _); return ""; }
            var time = info.LastWriteTimeUtc.Ticks;
            if (stats.TryGetValue(path, out var s) && s.Time == time && s.Size == info.Length) return s.Hash;
            if (Math.Abs((DateTime.UtcNow - info.LastWriteTimeUtc).TotalMilliseconds) < 150) return null;
            string hash;
            try { hash = ProjectPath.HashFile(info.FullName); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            info.Refresh();
            if (!info.Exists || info.LastWriteTimeUtc.Ticks != time) return null;
            stats[path] = new Stat { Time = time, Size = info.Length, Hash = hash };
            return hash;
        }

        /// <summary>
        /// The one place that decides what happens to a file. Returns false if it must wait for a .meta.
        /// Called with the lock held; <paramref name="local"/> may be slightly stale.
        /// </summary>
        bool Reconcile(string path, string local)
        {
            string theirs = Get(remote, path), basis = Get(agreed, path);
            if (discard.Contains(path))
            {
                if (theirs == "" && local != "") { SetWant(path, ""); return true; }
                discard.Remove(path);
            }
            if (local == theirs)
            {
                Agree(path, theirs);
                wants.Remove(path);
                return true;
            }
            if (inflight.ContainsKey(path)) return true;
            if (local == basis || theirs != basis) { SetWant(path, theirs); return true; }

            // Only our side changed. The scan may have started before Apply wrote this file, so look again first:
            // sending a stale version here would undo a friend's change.
            wants.Remove(path);
            var info = new FileInfo(ProjectPath.Absolute(root, path));
            if (local == "") { if (ProjectPath.ExistsExact(root, path)) return true; }
            else
            {
                if (!info.Exists || !stats.TryGetValue(path, out var s) || s.Hash != local
                    || s.Time != info.LastWriteTimeUtc.Ticks || s.Size != info.Length) return true;
                if (ProjectPath.HasMeta(path) && !path.EndsWith(".meta", StringComparison.Ordinal) && !File.Exists(info.FullName + ".meta")) return false;
            }
            var l = link;
            if (l == null) return true;
            var put = new JObj { ["p"] = path, ["h"] = local, ["b"] = basis };
            if (local != "" && sceneMeta.TryGetValue(path, out var meta))
            {
                // Kept until the host confirms, so a retry or reconnect sends it again.
                put["scene"] = meta;
                inflightMeta[path] = meta;
            }
            inflight[path] = local;
            l.Send("put", put);
            return true;
        }

        void SetWant(string path, string hash)
        {
            if (!wants.TryGetValue(path, out var w) || w.Hash != hash) wants[path] = new Want { Hash = hash, Since = DateTime.UtcNow };
            if (hash == "" || fetching.Contains(hash) || File.Exists(Path.Combine(IncomingDir, hash))) return;
            fetching.Add(hash);
            var part = new FileInfo(Path.Combine(IncomingDir, hash + ".part"));
            link?.Send("get", new JObj { ["h"] = hash, ["o"] = part.Exists ? part.Length : 0L });
        }

        // ---------- Applying ----------

        /// <summary>
        /// Writes finished downloads into the project and returns the paths that changed. Waits for the whole set,
        /// so a plugin's scripts arrive together instead of compiling half-copied. Call from the main thread.
        /// </summary>
        public List<string> Apply(Func<string, bool> filter = null, Action<Dictionary<string, string>> before = null)
        {
            var done = new List<string>();
            lock (gate)
            {
                if (!manifestReady || wants.Count == 0) return done;
                var now = DateTime.UtcNow;
                if (fetching.Count > 0)
                {
                    if (firstBatch) return done;
                    var oldest = now;
                    foreach (var w in wants) if (w.Value.Since < oldest) oldest = w.Value.Since;
                    if ((now - oldest).TotalSeconds < 8) return done;
                }

                var deletes = new List<string>();
                var writes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var w in wants)
                {
                    if (filter != null && !filter(w.Key)) continue;
                    if (ProjectPath.CrossesLink(root, w.Key)) continue;
                    if (w.Value.Hash == "") deletes.Add(w.Key);
                    else if (File.Exists(Path.Combine(IncomingDir, w.Value.Hash))
                             && ((now - w.Value.Since).TotalSeconds > 15 || CompanionReady(w.Key, w.Value.Hash)))
                        writes[w.Key] = w.Value.Hash;
                }
                if (deletes.Count == 0 && writes.Count == 0) return done;
                firstBatch = false;
                if (before != null)
                {
                    var plan = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var d in deletes) plan[d] = null;
                    foreach (var w in writes) plan[w.Key] = Path.Combine(IncomingDir, w.Value);
                    before(plan);
                }

                foreach (var path in deletes) if (TryWrite(path, "")) done.Add(path);
                RemoveEmptyFolders(deletes);
                foreach (var w in writes) if (TryWrite(w.Key, w.Value)) done.Add(w.Key);

                var needed = new HashSet<string>();
                foreach (var w in wants) needed.Add(w.Value.Hash);
                foreach (var w in writes)
                    if (!needed.Contains(w.Value)) File.Delete(Path.Combine(IncomingDir, w.Value));
            }
            Kick();
            return done;
        }

        /// <summary>An asset and its .meta have to land together, or Unity invents a new GUID and breaks references.</summary>
        bool CompanionReady(string path, string hash)
        {
            if (!ProjectPath.HasMeta(path)) return true;
            var isMeta = path.EndsWith(".meta", StringComparison.Ordinal);
            var other = isMeta ? path.Substring(0, path.Length - 5) : path + ".meta";
            if (wants.TryGetValue(other, out var w)) return w.Hash != "" && File.Exists(Path.Combine(IncomingDir, w.Hash));
            var absolute = ProjectPath.Absolute(root, other);
            if (File.Exists(absolute) || Directory.Exists(absolute)) return true;
            return isMeta && IsFolderMeta(Path.Combine(IncomingDir, hash));
        }

        static bool IsFolderMeta(string file) => new FileInfo(file).Length < 1 << 16 && File.ReadAllText(file).Contains("folderAsset: yes");

        bool TryWrite(string path, string hash)
        {
            var absolute = ProjectPath.Absolute(root, path);
            try
            {
                // Writing over a file that differs only in case would keep the old name.
                var old = hash == "" ? path : ProjectPath.FixCase(root, path);
                if (ProjectPath.ExistsExact(root, path))
                {
                    var current = ProjectPath.HashFile(absolute);
                    if (current == hash) { Applied(path, hash); return false; }
                    if (current != Get(agreed, path) && current != Get(agreed, old))
                    {
                        Backup(absolute, ConflictsDir, path);
                        if (discard.Contains(path)) { if (discard.Count <= 5) Log.Enqueue("Set aside " + path); }
                        else Log.Enqueue("Conflict: your version of " + path + " was saved to the Conflicts folder");
                    }
                    else if (hash == "") Backup(absolute, TrashDir, path);
                }
                if (hash == "")
                {
                    if (ProjectPath.ExistsExact(root, path))
                    {
                        File.SetAttributes(absolute, FileAttributes.Normal);
                        File.Delete(absolute);
                    }
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(absolute));
                    var temp = Path.Combine(IncomingDir, "apply.tmp");
                    File.Copy(Path.Combine(IncomingDir, hash), temp, true);
                    File.SetLastWriteTimeUtc(temp, DateTime.UtcNow);
                    ProjectPath.MoveOver(temp, absolute);
                    if (path.EndsWith(".meta", StringComparison.Ordinal) && IsFolderMeta(absolute))
                        Directory.CreateDirectory(absolute.Substring(0, absolute.Length - 5));
                }
                Applied(path, hash);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // Typically a plugin DLL that Windows has locked. It stays wanted and is retried.
                LastError = "Could not update " + path + ": " + e.Message;
                return false;
            }
        }

        void Applied(string path, string hash)
        {
            wants.Remove(path);
            discard.Remove(path);
            stats.TryRemove(path, out _);
            Agree(path, hash);
        }

        void Backup(string absolute, string folder, string path)
        {
            var target = Path.Combine(folder, DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss.fff"), path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(absolute, target, true);
        }

        void RemoveEmptyFolders(List<string> deleted)
        {
            var folders = new List<string>();
            foreach (var path in deleted)
                if (path.EndsWith(".meta", StringComparison.Ordinal)) folders.Add(ProjectPath.Absolute(root, path.Substring(0, path.Length - 5)));
            folders.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (var f in folders)
            {
                if (!Directory.Exists(f)) continue;
                var junk = Path.Combine(f, ".DS_Store");
                if (File.Exists(junk)) File.Delete(junk);
                using (var e = Directory.EnumerateFileSystemEntries(f).GetEnumerator())
                    if (e.MoveNext()) continue;
                try { Directory.Delete(f); } catch (IOException) { }
            }
        }
    }
}
