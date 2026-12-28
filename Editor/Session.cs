using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Jamroom
{
    sealed class Friend
    {
        public string Id, Name, Scene = "";
        public Color Color;
        public bool HasCamera;
        public Vector3 Position, Pivot;
        public Quaternion Rotation = Quaternion.identity;
        public float Size = 10;
        public List<string> Selection = new List<string>();
    }

    /// <summary>
    /// Owns the running session. Script reloads throw away all state in the editor, so the session closes just
    /// before a reload and resumes by itself right after.
    /// </summary>
    [InitializeOnLoad]
    static class Session
    {
        const string RunningKey = "Jamroom.Running";
        const string PeerKey = "Jamroom.Peer";
        const string NamePref = "Jamroom.Name";
        const string PublicAddressPref = "Jamroom.PublicAddress";
        const string LastCodePref = "Jamroom.LastCode.";

        static Host host;
        static SyncClient client;
        static LiveScenes live;
        static double nextFiles, nextCapture, nextPresence, nextOrphanRefresh;
        static int lastOrphans;
        static bool resumed;
        static string lastPresence = "";

        public static readonly Dictionary<string, Friend> Friends = new Dictionary<string, Friend>();
        public static readonly List<string> Activity = new List<string>();
        public static event Action Changed;

        public static bool Running => client != null;
        public static bool Hosting => host != null;
        public static SyncClient Client => client;
        public static LiveScenes Live => live;
        public static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);
        public static string StateDir => Path.Combine(ProjectRoot, "Library", "Jamroom");

        public static string UserName
        {
            get => EditorPrefs.GetString(NamePref, "");
            set => EditorPrefs.SetString(NamePref, value);
        }

        public static string PublicAddress
        {
            get => EditorPrefs.GetString(PublicAddressPref, "");
            set => EditorPrefs.SetString(PublicAddressPref, value.Trim());
        }

        /// <summary>Remembered per project, so reopening it offers the same session.</summary>
        public static string LastCode
        {
            get => EditorPrefs.GetString(LastCodePref + ProjectRoot, "");
            private set => EditorPrefs.SetString(LastCodePref + ProjectRoot, value);
        }

        static bool playing;

        /// <summary>
        /// False from the moment Play mode starts until the edited scenes are back. Right after pressing Stop,
        /// isPlayingOrWillChangePlaymode is already false while the game's objects are still in the scene, so on its
        /// own it would let them through as edits.
        /// </summary>
        public static bool Editing => !playing && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode;

        static Session()
        {
            // Registered before any LiveScenes, so this is up to date when they hear about the same change.
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.ExitingPlayMode) playing = true;
                else if (change == PlayModeStateChange.EnteredEditMode) playing = false;
            };
            AssemblyReloadEvents.beforeAssemblyReload += () => Close(true);
            EditorApplication.quitting += () => Close(false);
            EditorApplication.update += Update;
        }

        static void Resume()
        {
            var text = SessionState.GetString(RunningKey, "");
            if (text == "") return;
            var o = Json.ParseObject(text);
            try
            {
                if (o.Bool("host")) Open(true, null, (int)o.Long("port"), true);
                else if (Invite.TryParse(o.Str("code"), out var invite)) Open(false, invite, 0, o.Bool("share"));
            }
            catch (Exception e)
            {
                SessionState.EraseString(RunningKey);
                Debug.LogError("Jamroom could not resume: " + e.Message);
            }
        }

        public static void StartHosting(int port = Invite.DefaultPort)
        {
            Stop();
            LiveScenes.StartFromSavedScenes("Library/Jamroom/Conflicts");
            Open(true, null, port, true);
        }

        /// <param name="shareMine">Add files only this project has to the session, instead of setting them aside.</param>
        public static void Join(Invite invite, bool shareMine)
        {
            Stop();
            LiveScenes.StartFromSavedScenes("Library/Jamroom/Conflicts");
            LastCode = invite.ToString();
            Open(false, invite, 0, shareMine);
        }

        static void Open(bool asHost, Invite invite, int port, bool share)
        {
            var peer = SessionState.GetString(PeerKey, "");
            if (peer == "") SessionState.SetString(PeerKey, peer = Guid.NewGuid().ToString("N"));
            var name = string.IsNullOrWhiteSpace(UserName) ? "Someone" : UserName.Trim();
            if (asHost)
            {
                host = new Host(Path.Combine(StateDir, "Host"));
                host.SetOwner(peer);
                try { host.Start(port); }
                catch
                {
                    host.Dispose();
                    host = null;
                    throw;
                }
                invite = host.CreateInvite(new[] { "127.0.0.1" });
            }
            client = new SyncClient(ProjectRoot, StateDir, invite, name, peer, share);
            live = new LiveScenes(client);
            client.Start();
            SessionState.SetString(RunningKey, Json.Write(new JObj
            {
                ["host"] = asHost, ["port"] = asHost ? host.Port : 0, ["code"] = asHost ? "" : invite.ToString(), ["share"] = share
            }));
            Changed?.Invoke();
        }

        /// <summary>
        /// Saves the shared scenes, then leaves. Saving matters: it ties the scene files to the live edits they
        /// contain, so coming back later neither repeats nor loses any.
        /// </summary>
        public static void Stop()
        {
            if (client != null && Editing)
            {
                live.Capture();
                foreach (var scene in live.UnsavedScenes()) UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene);
                client.WaitUntilSent(3000);
            }
            Close(false);
            SessionState.EraseString(RunningKey);
            LiveScenes.Forget();
            Friends.Clear();
            Changed?.Invoke();
        }

        static void Close(bool reloading)
        {
            if (reloading) live?.Persist();
            live?.Dispose();
            client?.Dispose();
            host?.Dispose();
            live = null;
            client = null;
            host = null;
        }

        /// <summary>The code to send to friends. Lists every address this machine might be reachable at.</summary>
        public static string InviteCode()
        {
            if (host == null) return LastCode;
            var addresses = new List<string>();
            if (PublicAddress != "") addresses.Add(PublicAddress);
            addresses.AddRange(Invite.LocalAddresses());
            addresses.Add("127.0.0.1");
            return host.CreateInvite(addresses).ToString();
        }

        public static void ResetInvite()
        {
            var port = host.Port;
            host.ResetSecret();
            Close(false);
            Friends.Clear();
            Open(true, null, port, true);
        }

        public static void Say(string text)
        {
            Activity.Add(DateTime.Now.ToString("HH:mm ") + text);
            if (Activity.Count > 100) Activity.RemoveAt(0);
            Changed?.Invoke();
        }

        // ---------- Main loop ----------

        static void Update()
        {
            if (!resumed)
            {
                // Not in the constructor, where scenes are not ready, and not with delayCall, which can stay pending
                // for as long as the editor is in the background.
                resumed = true;
                if (client == null) Resume();
            }
            if (client == null) return;
            while (client.Log.TryDequeue(out var line)) Say(line);
            // Friends' changes wait while the game runs here, and are applied when it stops.
            if (!Editing) return;

            var now = EditorApplication.timeSinceStartup;
            if (now >= nextCapture)
            {
                nextCapture = now + 0.08;
                live.Capture();
                live.SaveDirtyAssets();
            }
            while (client.Inbox.TryDequeue(out var m))
            {
                Handle(m);
                if (EditorApplication.timeSinceStartup - now > 0.015) break;
            }
            if (now >= nextPresence)
            {
                nextPresence = now + 0.2;
                SendPresence();
                Changed?.Invoke();
            }
            if (now >= nextFiles)
            {
                ApplyFiles();
                nextFiles = EditorApplication.timeSinceStartup + 0.25;
            }
        }

        static void Handle(Message m)
        {
            switch (m.Type)
            {
                case "welcome":
                    Friends.Clear();
                    foreach (JObj p in m.Head.List("peers")) Add(p);
                    lastPresence = "";
                    live.Handle(m);
                    Say("Connected");
                    break;
                case "disconnected":
                    Friends.Clear();
                    live.Handle(m);
                    Say("Connection lost, trying again");
                    break;
                case "join":
                    Add(m.Head);
                    lastPresence = "";
                    Say(m.Head.Str("name") + " joined");
                    break;
                case "leave":
                    if (Friends.TryGetValue(m.Head.Str("id"), out var gone)) Say(gone.Name + " left");
                    Friends.Remove(m.Head.Str("id"));
                    break;
                case "presence": ReadPresence(m.Head); break;
                default: live.Handle(m); break;
            }
        }

        static void Add(JObj p)
        {
            var hash = 0;
            foreach (var c in p.Str("id")) hash = hash * 31 + c & 0xffff;
            Friends[p.Str("id")] = new Friend { Id = p.Str("id"), Name = p.Str("name"), Color = Color.HSVToRGB(hash % 360 / 360f, 0.65f, 1f) };
        }

        static void SendPresence()
        {
            var view = SceneView.lastActiveSceneView;
            var head = new JObj { ["scene"] = live.ActiveSceneId, ["sel"] = live.SelectedIds() };
            if (view != null && view.camera != null)
            {
                Vector3 p = view.camera.transform.position, v = view.pivot;
                var r = view.rotation;
                head["cam"] = new List<object> { p.x, p.y, p.z, v.x, v.y, v.z, r.x, r.y, r.z, r.w, view.size };
            }
            var text = Json.Write(head);
            if (text != lastPresence && client.Send("presence", head)) lastPresence = text;
        }

        static void ReadPresence(JObj h)
        {
            if (!Friends.TryGetValue(h.Str("id"), out var f)) return;
            f.Scene = h.Str("scene");
            f.Selection = h.List("sel").OfType<string>().ToList();
            var cam = h.List("cam").Select(n => n is double d ? (float)d : n is long l ? l : 0f).ToArray();
            f.HasCamera = cam.Length == 11;
            if (f.HasCamera)
            {
                f.Position = new Vector3(cam[0], cam[1], cam[2]);
                f.Pivot = new Vector3(cam[3], cam[4], cam[5]);
                // The Scene view's own rotation drifts off unit length, which Unity refuses to draw with.
                f.Rotation = new Quaternion(cam[6], cam[7], cam[8], cam[9]).normalized;
                f.Size = cam[10];
            }
            SceneView.RepaintAll();
        }

        static void ApplyFiles()
        {
            // Never swap files under a compile, an import, or somebody's mouse drag.
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || GUIUtility.hotControl != 0) return;
            var now = EditorApplication.timeSinceStartup;
            var open = LiveScenes.OpenPaths();

            var changed = client.Apply(p => !open.Contains(p), BeforeWriting);
            if (changed.Count > 0)
            {
                Say(changed.Count == 1 ? "Updated " + changed[0] : "Updated " + changed.Count + " files");
                AssetDatabase.Refresh();
                if (changed.Any(p => p.StartsWith("Packages/", StringComparison.Ordinal))) UnityEditor.PackageManager.Client.Resolve();
                if (changed.Any(p => p.StartsWith("ProjectSettings/", StringComparison.Ordinal)))
                    Say("Project settings changed. Some only take effect after restarting Unity.");
                live.RetryDeferred();
                return; // Open scenes may use these files, so they wait for the import.
            }

            live.Capture();
            foreach (var path in client.Apply(p => open.Contains(p)))
            {
                Say("Loaded the latest " + Path.GetFileNameWithoutExtension(path));
                live.Reload(path);
            }

            var orphans = client.WaitingForMeta;
            if (orphans > 0 && orphans != lastOrphans && now > nextOrphanRefresh)
            {
                nextOrphanRefresh = now + 3;
                lastOrphans = orphans;
                AssetDatabase.Refresh(); // Creates the missing .meta files.
            }
            else if (orphans == 0) lastOrphans = 0;
        }

        /// <summary>
        /// The host's package list may not mention Jamroom, or may point at a folder on their disk. Keep a private copy
        /// in this project first, or taking over their list would uninstall Jamroom here.
        /// </summary>
        static void BeforeWriting(Dictionary<string, string> plan)
        {
            if (!plan.TryGetValue("Packages/manifest.json", out var incoming) || incoming == null) return;
            var embedded = Path.Combine(ProjectRoot, "Packages", ProjectPath.OwnPackage);
            if (Directory.Exists(embedded)) return;
            string source = null;
            try
            {
                source = Json.ParseObject(File.ReadAllText(incoming)).Obj("dependencies")?.Str(ProjectPath.OwnPackage);
            }
            catch (FormatException) { }
            if (!string.IsNullOrEmpty(source) && !source.StartsWith("file:", StringComparison.Ordinal)) return;
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Session).Assembly);
            if (package == null) return;
            CopyFolder(package.resolvedPath, embedded);
            Say("Copied Jamroom into this project's Packages folder");
        }

        static void CopyFolder(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(from))
            {
                var name = Path.GetFileName(d);
                if (name[0] != '.' && !name.EndsWith("~", StringComparison.Ordinal)) CopyFolder(d, Path.Combine(to, name));
            }
        }
    }
}
