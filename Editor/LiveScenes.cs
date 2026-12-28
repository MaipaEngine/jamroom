using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
#if UNITY_6000_4_OR_NEWER
using ObjectKey = UnityEngine.EntityId;
#else
using ObjectKey = System.Int32;
#endif

namespace Jamroom
{
    /// <summary>
    /// Sends edits to open scenes as they happen and applies everyone else's.
    ///
    /// Objects saved in the scene file are identified by their file id ("f:"), which is the same for everybody.
    /// Objects created since the last save get a random id ("n:"), and whoever saves the scene tells the others
    /// which file id each one became. Every edit has an author and number, so after loading a newly saved scene
    /// only the edits that the file does not contain yet are replayed on top.
    /// </summary>
    sealed class LiveScenes : IDisposable
    {
        const string StoreKey = "Jamroom.Live";
        const string ObjectComponent = "@";

        sealed class SceneInfo
        {
            public string Id;
            public Scene Scene;
            public bool Ready;
            /// <summary>The journal request we are waiting for. Replies to older ones describe an older file.</summary>
            public long Request;
            public JObj Clock = new JObj();
            public readonly Dictionary<string, GameObject> Objects = new Dictionary<string, GameObject>();
            /// <summary>Edits that need an asset or script which has not arrived yet, in order.</summary>
            public List<JObj> Deferred = new List<JObj>();
            /// <summary>Order of the root objects when last looked at. Older Unity versions do not report changes to it.</summary>
            public List<string> Roots = new List<string>();
        }

        readonly SyncClient client;
        readonly Dictionary<string, SceneInfo> scenes = new Dictionary<string, SceneInfo>();
        readonly Dictionary<ObjectKey, string> ids = new Dictionary<ObjectKey, string>();
        readonly Dictionary<string, string> alias = new Dictionary<string, string>();
        /// <summary>Last known state, used to send only what really changed and to ignore echoes of remote edits.</summary>
        readonly Dictionary<string, JObj> known = new Dictionary<string, JObj>();
        readonly Dictionary<string, string> shape = new Dictionary<string, string>();
        readonly Dictionary<string, string> place = new Dictionary<string, string>();
        readonly HashSet<string> destroyed = new HashSet<string>();
        readonly List<JObj> outbox = new List<JObj>();
        readonly HashSet<long> sent = new HashSet<long>();
        long lastNumber, lastRequest;
        /// <summary>Parents ("" for the scene root) whose children two people changed at once, and when to settle their order.</summary>
        readonly Dictionary<string, double> unsettled = new Dictionary<string, double>();
        public static Action<string> Trace;

        readonly List<ObjectKey> created = new List<ObjectKey>();
        readonly HashSet<ObjectKey> restructured = new HashSet<ObjectKey>();
        readonly HashSet<ObjectKey> moved = new HashSet<ObjectKey>();
        readonly HashSet<ObjectKey> edited = new HashSet<ObjectKey>();
        readonly HashSet<ObjectKey> reordered = new HashSet<ObjectKey>();
        bool hierarchyChanged;
        double nextLook;
        readonly List<ObjectKey> removed = new List<ObjectKey>();
        readonly Dictionary<string, double> dirtyAssets = new Dictionary<string, double>();

        public int EditsApplied { get; private set; }

        static bool Editing => Session.Editing;

        public LiveScenes(SyncClient syncClient)
        {
            client = syncClient;
            ObjectChangeEvents.changesPublished += OnChanges;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            EditorSceneManager.sceneOpened += OnOpened;
            EditorSceneManager.sceneClosed += OnClosed;
            EditorSceneManager.sceneSaving += OnSaving;
            EditorSceneManager.sceneSaved += OnSaved;
            EditorApplication.playModeStateChanged += OnPlayMode;
            Selection.selectionChanged += RememberSelection;
            if (Editing) TrackOpenScenes(true);
        }

        public void Dispose()
        {
            ObjectChangeEvents.changesPublished -= OnChanges;
            EditorApplication.hierarchyChanged -= OnHierarchyChanged;
            EditorSceneManager.sceneOpened -= OnOpened;
            EditorSceneManager.sceneClosed -= OnClosed;
            EditorSceneManager.sceneSaving -= OnSaving;
            EditorSceneManager.sceneSaved -= OnSaved;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            Selection.selectionChanged -= RememberSelection;
        }

        // ---------- Unity API differences ----------

#if UNITY_6000_4_OR_NEWER
        static ObjectKey Key(Object o) => o.GetEntityId();
        static Object FromKey(ObjectKey k) => EditorUtility.EntityIdToObject(k);
#else
        static ObjectKey Key(Object o) => o.GetInstanceID();
        static Object FromKey(ObjectKey k) => EditorUtility.InstanceIDToObject(k);
#endif

        void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (!Editing) return;
            for (var i = 0; i < stream.length; i++)
            {
                switch (stream.GetEventType(i))
                {
#if UNITY_6000_4_OR_NEWER
                    case ObjectChangeKind.CreateGameObjectHierarchy: stream.GetCreateGameObjectHierarchyEvent(i, out var c); created.Add(c.entityId); break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy: stream.GetChangeGameObjectStructureHierarchyEvent(i, out var h); Restructure(h.entityId); break;
                    case ObjectChangeKind.ChangeGameObjectStructure: stream.GetChangeGameObjectStructureEvent(i, out var s); restructured.Add(s.entityId); break;
                    case ObjectChangeKind.ChangeGameObjectParent: stream.GetChangeGameObjectParentEvent(i, out var p); moved.Add(p.entityId); break;
                    case ObjectChangeKind.ChangeChildrenOrder: stream.GetChangeChildrenOrderEvent(i, out var o); reordered.Add(o.entityId); break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties: stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var e); edited.Add(e.entityId); break;
                    case ObjectChangeKind.DestroyGameObjectHierarchy: stream.GetDestroyGameObjectHierarchyEvent(i, out var d); removed.Add(d.entityId); break;
                    case ObjectChangeKind.CreateAssetObject: stream.GetCreateAssetObjectEvent(i, out var ca); AssetDirty(ca.guid); break;
                    case ObjectChangeKind.ChangeAssetObjectProperties: stream.GetChangeAssetObjectPropertiesEvent(i, out var a); AssetDirty(a.guid); break;
#else
                    case ObjectChangeKind.CreateGameObjectHierarchy: stream.GetCreateGameObjectHierarchyEvent(i, out var c); created.Add(c.instanceId); break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy: stream.GetChangeGameObjectStructureHierarchyEvent(i, out var h); Restructure(h.instanceId); break;
                    case ObjectChangeKind.ChangeGameObjectStructure: stream.GetChangeGameObjectStructureEvent(i, out var s); restructured.Add(s.instanceId); break;
                    case ObjectChangeKind.ChangeGameObjectParent: stream.GetChangeGameObjectParentEvent(i, out var p); moved.Add(p.instanceId); break;
                    case ObjectChangeKind.ChangeChildrenOrder: stream.GetChangeChildrenOrderEvent(i, out var o); reordered.Add(o.instanceId); break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties: stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var e); edited.Add(e.instanceId); break;
                    case ObjectChangeKind.DestroyGameObjectHierarchy: stream.GetDestroyGameObjectHierarchyEvent(i, out var d); removed.Add(d.instanceId); break;
                    case ObjectChangeKind.CreateAssetObject: stream.GetCreateAssetObjectEvent(i, out var ca); AssetDirty(ca.guid); break;
                    case ObjectChangeKind.ChangeAssetObjectProperties: stream.GetChangeAssetObjectPropertiesEvent(i, out var a); AssetDirty(a.guid); break;
#endif
                }
            }
        }

        void OnHierarchyChanged() => hierarchyChanged = true;

        /// <summary>A whole subtree changed, for example by unpacking a prefab or undoing a deletion.</summary>
        void Restructure(ObjectKey key)
        {
            if (!(FromKey(key) is GameObject root)) return;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!ids.ContainsKey(Key(t.gameObject))) created.Add(Key(t.gameObject));
                restructured.Add(Key(t.gameObject));
            }
        }

        // ---------- Tracking scenes and ids ----------

        void TrackOpenScenes(bool restore)
        {
            scenes.Clear();
            ids.Clear();
            JObj saved = null;
            if (restore)
            {
                var text = SessionState.GetString(StoreKey, "");
                if (text != "") saved = Json.ParseObject(text);
                if (saved != null && saved.Str("peer") != client.PeerId) saved = null;
            }
            if (saved != null)
            {
                foreach (var a in saved.Obj("alias")) alias[a.Key] = (string)a.Value;
                if (outbox.Count == 0) foreach (var op in saved.List("outbox")) outbox.Add((JObj)op);
            }
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var info = Track(SceneManager.GetSceneAt(i));
                var old = info == null ? null : saved?.Obj("scenes")?.Obj(info.Id);
                if (old == null) continue;
                info.Clock = old.Obj("clock");
                foreach (var n in old.Obj("new"))
                {
                    var go = AtIndexPath(info.Scene, (string)n.Value);
                    if (go != null) Register(info, n.Key, go);
                }
                RememberRoots(info);
            }
            RequestJournals();
        }

        SceneInfo Track(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrEmpty(scene.path)) return null;
            var id = AssetDatabase.AssetPathToGUID(scene.path);
            if (string.IsNullOrEmpty(id)) return null;
            var info = new SceneInfo { Id = id, Scene = scene };
            scenes[id] = info;
            RegisterFileIds(info, null);
            RememberRoots(info);
            return info;
        }

        /// <summary>
        /// Reads the file id of every object. After saving, objects keep the id they already have, and
        /// <paramref name="renamed"/> receives the file id of each. Switching right away would be wrong: if a friend's
        /// save wins, the file ids of ours never exist for anybody else.
        /// </summary>
        void RegisterFileIds(SceneInfo info, JObj renamed)
        {
            var all = new List<Object>();
            foreach (var root in info.Scene.GetRootGameObjects())
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    if ((t.gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0) all.Add(t.gameObject);
            var found = new GlobalObjectId[all.Count];
            GlobalObjectId.GetGlobalObjectIdsSlow(all.ToArray(), found);
            for (var i = 0; i < found.Length; i++)
            {
                if (found[i].targetObjectId == 0) continue;
                var id = "f:" + found[i].targetObjectId + "-" + found[i].targetPrefabId;
                var go = (GameObject)all[i];
                if (renamed != null && ids.TryGetValue(Key(go), out var old) && old != id)
                {
                    renamed[old] = id;
                    info.Objects[id] = go;
                    continue;
                }
                Register(info, id, go);
            }
        }

        void Register(SceneInfo info, string id, GameObject go)
        {
            info.Objects[id] = go;
            ids[Key(go)] = id;
            destroyed.Remove(id);
        }

        SceneInfo InfoFor(Scene scene)
        {
            foreach (var s in scenes.Values) if (s.Scene == scene) return s;
            return null;
        }

        string IdOf(Object o) => ids.TryGetValue(Key(o), out var id) ? id : null;

        GameObject Find(SceneInfo info, string id)
        {
            for (var i = 0; i < 8; i++)
            {
                if (info.Objects.TryGetValue(id, out var go) && go != null) return go;
                if (!alias.TryGetValue(id, out id)) return null;
            }
            return null;
        }

        void AddAliases(SceneInfo info, JObj map)
        {
            if (map == null) return;
            foreach (var a in map)
            {
                if (!(a.Value is string to)) continue;
                alias[a.Key] = to;
                if (info != null && info.Objects.TryGetValue(a.Key, out var go) && !info.Objects.ContainsKey(to)) info.Objects[to] = go;
            }
        }

        static string IndexPath(Transform t)
        {
            var path = t.GetSiblingIndex().ToString();
            while ((t = t.parent) != null) path = t.GetSiblingIndex() + "/" + path;
            return path;
        }

        static GameObject AtIndexPath(Scene scene, string path)
        {
            Transform t = null;
            foreach (var part in path.Split('/'))
            {
                var i = int.Parse(part);
                if (t == null)
                {
                    var roots = scene.GetRootGameObjects();
                    if (i >= roots.Length) return null;
                    t = roots[i].transform;
                }
                else if (i >= t.childCount) return null;
                else t = t.GetChild(i);
            }
            return t == null ? null : t.gameObject;
        }

        /// <summary>
        /// Remembers what cannot be recomputed after a script reload or play mode. The hierarchy itself is the same
        /// afterwards, so unsaved objects are found again by position.
        /// </summary>
        public void Persist()
        {
            if (!Editing) return;
            Capture();
            Store();
        }

        void Store()
        {
            var all = new JObj();
            foreach (var s in scenes.Values)
            {
                var unsaved = new JObj();
                foreach (var o in s.Objects)
                    if (o.Value != null && !o.Key.StartsWith("f:", StringComparison.Ordinal) && IdOf(o.Value) == o.Key) unsaved[o.Key] = IndexPath(o.Value.transform);
                // With edits still waiting, replay the whole journal afterwards so everything lands in the right order.
                all[s.Id] = new JObj { ["clock"] = s.Deferred.Count > 0 ? new JObj() : SafeClock(s), ["new"] = unsaved };
            }
            SessionState.SetString(StoreKey, Json.Write(new JObj { ["peer"] = client.PeerId, ["alias"] = alias, ["outbox"] = outbox, ["scenes"] = all }));
        }

        public static void Forget() => SessionState.EraseString(StoreKey);

        void OnPlayMode(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode)
            {
                Capture(true);
                Store();
            }
            else if (change == PlayModeStateChange.EnteredEditMode)
            {
                // Anything noted before this moment was about the game's copy of the scene.
                created.Clear();
                removed.Clear();
                restructured.Clear();
                moved.Clear();
                reordered.Clear();
                edited.Clear();
                TrackOpenScenes(true);
            }
        }

        void OnOpened(Scene scene, OpenSceneMode mode)
        {
            if (!Editing) return;
            foreach (var s in scenes.Values.Where(s => !s.Scene.IsValid() || !s.Scene.isLoaded).ToList()) scenes.Remove(s.Id);
            known.Clear();
            shape.Clear();
            place.Clear();
            var info = Track(scene);
            if (info != null) RequestJournal(info);
            else Session.Say("Save this scene inside Assets to share it live.");
        }

        void OnClosed(Scene scene)
        {
            var info = InfoFor(scene);
            if (info != null) scenes.Remove(info.Id);
        }

        void OnSaving(Scene scene, string path)
        {
            if (Editing) Capture();
        }

        void OnSaved(Scene scene)
        {
            if (!Editing) return;
            var id = AssetDatabase.AssetPathToGUID(scene.path);
            if (string.IsNullOrEmpty(id)) return;
            var info = InfoFor(scene);
            if (info == null || info.Id != id)
            {
                // First save of a new scene, or "Save As": from now on this is a different shared scene.
                if (info != null) scenes.Remove(info.Id);
                info = Track(scene);
                if (info != null) RequestJournal(info);
                return;
            }
            var renamed = new JObj();
            RegisterFileIds(info, renamed);
            client.SetSceneMeta(scene.path, new JObj { ["s"] = id, ["clock"] = SafeClock(info), ["alias"] = renamed });
        }

        /// <summary>The newest edit of each author this scene contains, stopping before any that are still deferred.</summary>
        static JObj SafeClock(SceneInfo info)
        {
            var clock = new JObj();
            foreach (var c in info.Clock) clock[c.Key] = c.Value;
            foreach (var op in info.Deferred)
                if (clock.Long(op.Str("a")) >= op.Long("n")) clock[op.Str("a")] = op.Long("n") - 1;
            return clock;
        }

        // ---------- Capturing local edits ----------

        void RememberSelection()
        {
            if (!Editing) return;
            foreach (var go in Selection.gameObjects)
            {
                var id = InfoFor(go.scene) == null ? null : IdOf(go);
                if (id == null || Selection.gameObjects.Length > 50) continue;
                foreach (var c in Components(go))
                    if (!known.ContainsKey(id + "|" + c.Key)) Remember(id, c.Key, c.Value);
            }
        }

        static IEnumerable<KeyValuePair<string, Object>> Components(GameObject go)
        {
            yield return new KeyValuePair<string, Object>(ObjectComponent, go);
            var counts = new Dictionary<Type, int>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue; // Missing script.
                counts.TryGetValue(c.GetType(), out var n);
                counts[c.GetType()] = n + 1;
                yield return new KeyValuePair<string, Object>(Types.Name(c.GetType()) + "#" + n, c);
            }
        }

        static Object FindComponent(GameObject go, string key)
        {
            foreach (var c in Components(go)) if (c.Key == key) return c.Value;
            return null;
        }

        string EncodeSceneObject(Object o)
        {
            var go = o is Component c ? c.gameObject : o as GameObject;
            var id = go == null ? null : IdOf(go);
            if (id == null) return null;
            foreach (var e in Components(go)) if (e.Value == o) return id + "|" + e.Key;
            return null;
        }

        Object DecodeSceneObject(SceneInfo info, string text)
        {
            var bar = text.IndexOf('|');
            var go = bar < 0 ? null : Find(info, text.Substring(0, bar));
            return go == null ? null : FindComponent(go, text.Substring(bar + 1));
        }

        JObj Remember(string id, string component, Object target)
        {
            var props = PropertyCodec.Read(target, EncodeSceneObject) ?? new JObj();
            known[id + "|" + component] = props;
            return props;
        }

        static string Shape(GameObject go) => string.Join(";", Components(go).Select(c => c.Key));

        string Place(GameObject go)
        {
            var parent = go.transform.parent;
            return (parent == null ? "" : IdOf(parent.gameObject)) + "|" + go.transform.GetSiblingIndex();
        }

        void Emit(SceneInfo info, string kind, string obj, JObj op)
        {
            lastNumber = Math.Max(lastNumber + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            op["n"] = lastNumber;
            op["s"] = info.Id;
            op["k"] = kind;
            op["o"] = obj;
            outbox.Add(op);
            Trace?.Invoke("emit " + kind + " " + obj + " " + lastNumber);
            // While a scene waits for its journal, the journal may still hold older edits of ours to replay.
            if (info.Ready) info.Clock[client.PeerId] = lastNumber;
        }

        /// <summary>Turns everything Unity reported since the last call into edits for the others.</summary>
        public void Capture(bool force = false)
        {
            if (!Editing && !force) return;
            // Unity can be late with hierarchyChanged, or skip it for objects made by scripts, so also look regularly.
            // Big scenes are checked less often to keep the cost below a few percent.
            var start = EditorApplication.timeSinceStartup;
            if (hierarchyChanged || start > nextLook)
            {
                hierarchyChanged = false;
                FindUnreported();
                var end = EditorApplication.timeSinceStartup;
                nextLook = end + Math.Max(1, (end - start) * 40);
            }
            foreach (var key in created)
            {
                if (!(FromKey(key) is GameObject go) || go == null) continue;
                var info = InfoFor(go.scene);
                if (info == null || (go.hideFlags & HideFlags.DontSaveInEditor) != 0) continue;
                var id = IdOf(go);
                if (id != null && !destroyed.Contains(id)) continue;
                while (go.transform.parent != null && IdOf(go.transform.parent.gameObject) == null) go = go.transform.parent.gameObject;
                Emit(info, "create", "", new JObj { ["nodes"] = Describe(info, go) });
            }
            created.Clear();

            foreach (var key in removed)
            {
                if (!ids.TryGetValue(key, out var id) || FromKey(key) != null) continue;
                foreach (var info in scenes.Values)
                {
                    if (!info.Objects.TryGetValue(id, out var go) || go != null) continue;
                    // The id is kept, so that undoing the deletion brings back the same object for everyone.
                    if (destroyed.Add(id)) Emit(info, "destroy", id, new JObj());
                    foreach (var o in info.Objects) if (o.Value == null) destroyed.Add(o.Key);
                }
            }
            removed.Clear();

            foreach (var key in restructured)
            {
                if (!(FromKey(key) is GameObject go) || go == null || !Known(go, out var info, out var id)) continue;
                if (shape.TryGetValue(id, out var old) && old == Shape(go)) { edited.Add(key); continue; }
                Emit(info, "struct", id, new JObj { ["c"] = DescribeComponents(id, go) });
            }
            restructured.Clear();

            foreach (var key in moved)
            {
                if (!(FromKey(key) is GameObject go) || go == null || !Known(go, out var info, out var id)) continue;
                var parent = go.transform.parent;
                var now = Place(go);
                if (place.TryGetValue(id, out var old) && old == now) continue;
                place[id] = now;
                var c = Components(go).First(e => e.Value is Transform);
                Emit(info, "move", id, new JObj
                {
                    ["p"] = parent == null ? "" : IdOf(parent.gameObject) ?? "", ["i"] = go.transform.GetSiblingIndex(), ["c"] = c.Key, ["v"] = Remember(id, c.Key, c.Value)
                });
            }
            moved.Clear();

            foreach (var key in reordered)
                if (FromKey(key) is GameObject go && go != null && Known(go, out var info, out var id))
                    EmitOrder(info, id, Enumerable.Range(0, go.transform.childCount).Select(i => go.transform.GetChild(i).gameObject));
            reordered.Clear();
            foreach (var info in scenes.Values)
            {
                var before = info.Roots;
                RememberRoots(info);
                if (before.SequenceEqual(info.Roots)) continue;
                // Objects that came or went are reported on their own. Only look at how the rest is arranged.
                var both = new HashSet<string>(before);
                both.IntersectWith(info.Roots);
                if (!before.Where(both.Contains).SequenceEqual(info.Roots.Where(both.Contains))) EmitOrder(info, "", info.Scene.GetRootGameObjects());
            }

            foreach (var key in edited)
            {
                var o = FromKey(key);
                var go = o is Component c ? c == null ? null : c.gameObject : o as GameObject;
                if (go == null || !Known(go, out var info, out var id)) continue;
                var component = Components(go).First(e => e.Value == o).Key;
                var full = id + "|" + component;
                known.TryGetValue(full, out var before);
                var now = Remember(id, component, o);
                var diff = new JObj();
                foreach (var p in now)
                    if (before == null || !before.TryGetValue(p.Key, out var was) || !Equals(was, p.Value)) diff[p.Key] = p.Value;
                // A reference we are still waiting for looks empty here. Sending that would erase it for everyone.
                foreach (var d in info.Deferred)
                    if (d.Str("k") == "props" && d.Str("o") == id && d.Str("c") == component)
                        foreach (var p in d.Obj("v").Keys) if (diff.Str(p, null) == "") diff.Remove(p);
                if (diff.Count > 0) Emit(info, "props", id, new JObj { ["c"] = component, ["v"] = diff });
            }
            edited.Clear();
            SettleOrder();
            SendOutbox();
        }

        /// <summary>
        /// Plugins and scripts often create or destroy objects without telling Unity's undo system, which means there
        /// is no change event. Looking at the hierarchy catches those too.
        /// </summary>
        void FindUnreported()
        {
            foreach (var info in scenes.Values)
            {
                if (!info.Scene.IsValid() || !info.Scene.isLoaded) continue;
                foreach (var root in info.Scene.GetRootGameObjects())
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        var go = t.gameObject;
                        if (ids.ContainsKey(Key(go))) continue;
                        // New children of a changed prefab appear in every editor by themselves.
                        if (PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go) && !PrefabUtility.IsAddedGameObjectOverride(go)) continue;
                        created.Add(Key(go));
                    }
                foreach (var o in info.Objects)
                    if (o.Value is null || o.Value != null || destroyed.Contains(o.Key)) continue;
                    else removed.Add(Key(o.Value));
            }
        }

        void RememberRoots(SceneInfo info) => info.Roots = !info.Scene.isLoaded ? new List<string>() : info.Scene.GetRootGameObjects().Select(IdOf).Where(i => i != null).ToList();

        bool Known(GameObject go, out SceneInfo info, out string id)
        {
            info = InfoFor(go.scene);
            id = info == null ? null : IdOf(go);
            return id != null;
        }

        void EmitOrder(SceneInfo info, string parent, IEnumerable<GameObject> children)
        {
            var order = children.Select(c => (object)IdOf(c)).Where(c => c != null).ToList();
            var text = string.Join(",", order);
            var key = info.Id + parent + "/order";
            if (place.TryGetValue(key, out var old) && old == text) return;
            place[key] = text;
            Emit(info, "order", parent, new JObj { ["ids"] = order });
        }

        List<object> Describe(SceneInfo info, GameObject root)
        {
            var all = root.GetComponentsInChildren<Transform>(true).Where(t => (t.gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0).ToList();
            foreach (var t in all) Register(info, IdOf(t.gameObject) ?? "n:" + Guid.NewGuid().ToString("N"), t.gameObject);
            var nodes = new List<object>();
            foreach (var t in all)
            {
                var go = t.gameObject;
                var id = IdOf(go);
                place[id] = Place(go);
                var node = new JObj
                {
                    ["id"] = id, ["p"] = t.parent == null ? "" : IdOf(t.parent.gameObject) ?? "", ["i"] = t.GetSiblingIndex(), ["c"] = DescribeComponents(id, go)
                };
                if (PrefabUtility.IsPartOfPrefabInstance(go))
                {
                    if (PrefabUtility.IsOutermostPrefabInstanceRoot(go) || PrefabUtility.IsAnyPrefabInstanceRoot(go) && PrefabUtility.IsAddedGameObjectOverride(go))
                        node["prefab"] = AssetDatabase.AssetPathToGUID(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go));
                    else node["source"] = SourceId(go);
                }
                nodes.Add(node);
            }
            return nodes;
        }

        static string SourceId(GameObject go)
        {
            var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
            return source != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out _, out long file) ? file.ToString() : "";
        }

        List<object> DescribeComponents(string id, GameObject go)
        {
            var list = new List<object>();
            foreach (var c in Components(go)) list.Add(new JObj { ["k"] = c.Key, ["v"] = Remember(id, c.Key, c.Value) });
            shape[id] = Shape(go);
            return list;
        }

        // ---------- Sending ----------

        void RequestJournals()
        {
            foreach (var s in scenes.Values) RequestJournal(s);
        }

        void RequestJournal(SceneInfo info)
        {
            info.Ready = false;
            info.Request = ++lastRequest;
            client.Send("journal", new JObj { ["s"] = info.Id, ["r"] = info.Request });
        }

        void SendOutbox()
        {
            foreach (var op in outbox)
            {
                if (sent.Contains(op.Long("n"))) continue;
                if (scenes.TryGetValue(op.Str("s"), out var info) && !info.Ready) continue;
                // Sent as a copy, because the connection writes it from another thread.
                var copy = new JObj();
                foreach (var e in op) copy[e.Key] = e.Value;
                if (!client.Send("op", copy)) return;
                sent.Add(op.Long("n"));
            }
        }

        // ---------- Receiving ----------

        public void Handle(Message m)
        {
            scenes.TryGetValue(m.Head.Str("s"), out var info);
            switch (m.Type)
            {
                case "welcome": sent.Clear(); RequestJournals(); break;
                case "disconnected":
                    sent.Clear();
                    foreach (var s in scenes.Values) s.Ready = false;
                    break;
                case "oack":
                    outbox.RemoveAll(o => o.Long("n") == m.Head.Long("n"));
                    sent.Remove(m.Head.Long("n"));
                    break;
                case "saved": AddAliases(info, m.Head.Obj("alias")); break;
                case "jbegin": AddAliases(info, m.Head.Obj("alias")); break;
                case "jend":
                    if (info == null || m.Head.Long("r") != info.Request) break;
                    foreach (var op in outbox) if (op.Str("s") == info.Id)
                    {
                        Apply(info, op, false);
                        info.Clock[client.PeerId] = op.Long("n");
                    }
                    info.Ready = true;
                    SendOutbox();
                    break;
                case "op":
                    // Live edits that arrive before the journal are part of it, so they can be skipped here.
                    if (info == null || (m.Head.ContainsKey("j") ? m.Head.Long("j") != info.Request : !info.Ready)) break;
                    if (m.Head.Long("n") <= info.Clock.Long(m.Head.Str("a"), -1)) break;
                    Capture();
                    Apply(info, m.Head, true);
                    NoticeOverlap(info, m.Head);
                    RememberRoots(info);
                    info.Clock[m.Head.Str("a")] = m.Head.Long("n");
                    EditsApplied++;
                    break;
            }
        }

        /// <summary>
        /// Two people adding or moving siblings at the same moment can see them in a different order. The one whose edit
        /// the host ordered last notices, because the other's arrives before the acknowledgement, and settles it by
        /// sending the full order once things are quiet.
        /// </summary>
        void NoticeOverlap(SceneInfo info, JObj op)
        {
            var kind = op.Str("k");
            if (kind == "props" || kind == "struct") return;
            foreach (var mine in outbox)
                if (mine.Str("s") == info.Id && mine.Str("k") != "props" && mine.Str("k") != "struct")
                    foreach (var parent in ParentsOf(mine)) unsettled[info.Id + "|" + parent] = 0;
            foreach (var key in unsettled.Keys.ToList()) unsettled[key] = EditorApplication.timeSinceStartup + 0.4;
        }

        static IEnumerable<string> ParentsOf(JObj op)
        {
            switch (op.Str("k"))
            {
                case "create": yield return ((JObj)op.List("nodes")[0]).Str("p"); break;
                case "move": yield return op.Str("p"); break;
                case "order": yield return op.Str("o"); break;
            }
        }

        void SettleOrder()
        {
            if (unsettled.Count == 0 || outbox.Count > 0) return;
            foreach (var u in unsettled.Where(u => u.Value < EditorApplication.timeSinceStartup).Select(u => u.Key).ToList())
            {
                unsettled.Remove(u);
                var bar = u.IndexOf('|');
                if (!scenes.TryGetValue(u.Substring(0, bar), out var info)) continue;
                var parent = u.Substring(bar + 1);
                var go = parent == "" ? null : Find(info, parent);
                if (parent != "" && go == null) continue;
                place.Remove(info.Id + parent + "/order");
                EmitOrder(info, parent, go == null ? info.Scene.GetRootGameObjects() : go.transform.Cast<Transform>().Select(t => t.gameObject));
            }
        }

        /// <summary>Tries again after files were imported or scripts compiled.</summary>
        public void RetryDeferred()
        {
            foreach (var info in scenes.Values)
            {
                if (info.Deferred.Count == 0) continue;
                var list = info.Deferred;
                info.Deferred = new List<JObj>();
                foreach (var op in list) Apply(info, op, true);
            }
        }

        void Apply(SceneInfo info, JObj op, bool remote)
        {
            Trace?.Invoke("apply " + op.Str("k") + " " + op.Str("o") + " " + op.Long("n") + (op.ContainsKey("j") ? " journal" : ""));
            try
            {
                switch (op.Str("k"))
                {
                    case "create": ApplyCreate(info, op); break;
                    case "destroy": ApplyDestroy(info, op); break;
                    case "struct": ApplyStruct(info, op, remote); break;
                    case "move": ApplyMove(info, op, remote); break;
                    case "order": ApplyOrder(info, op); break;
                    case "props": ApplyProps(info, op, remote); break;
                }
            }
            catch (Exception e)
            {
                // One odd component must not stop the rest of the scene from syncing. It is corrected on save.
                Debug.LogWarning("Jamroom could not apply a live edit: " + e.Message);
            }
        }

        /// <summary>
        /// If our own edit of the same thing is not acknowledged yet, the host ordered it after this one. Everybody
        /// else will end up with ours, so we keep it too.
        /// </summary>
        bool Overruled(string kind, string obj) => outbox.Any(o => o.Str("k") == kind && o.Str("o") == obj);

        GameObject Target(SceneInfo info, JObj op)
        {
            var go = Find(info, op.Str("o"));
            // The object may be part of a creation that is still waiting. Otherwise it is gone, and so is the edit.
            if (go == null && info.Deferred.Any(d => d.Str("k") == "create")) info.Deferred.Add(op);
            return go;
        }

        void ApplyCreate(SceneInfo info, JObj op)
        {
            var nodes = op.List("nodes").Cast<JObj>().ToList();
            foreach (var n in nodes)
            {
                var guid = n.Str("prefab");
                if (guid != "" && AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(guid)) == null) { info.Deferred.Add(op); return; }
            }
            var first = nodes.Count == 0 ? "" : nodes[0].Str("p");
            if (first != "" && Find(info, first) == null)
            {
                if (info.Deferred.Any(d => d.Str("k") == "create")) info.Deferred.Add(op);
                return;
            }

            var parts = new Dictionary<string, GameObject>();
            var fresh = new List<JObj>();
            foreach (var n in nodes)
            {
                if (Find(info, n.Str("id")) != null) continue;
                var parent = n.Str("p") == "" ? null : Find(info, n.Str("p"));
                if (parent == null && n.Str("p") != "") continue;
                GameObject go;
                if (n.Str("prefab") != "")
                {
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(n.Str("prefab")));
                    go = (GameObject)PrefabUtility.InstantiatePrefab(asset, info.Scene);
                    foreach (var t in go.GetComponentsInChildren<Transform>(true))
                        if (t.gameObject != go) parts[SourceId(t.gameObject)] = t.gameObject;
                }
                else if (n.Str("source") != "" && parts.TryGetValue(n.Str("source"), out go)) parts.Remove(n.Str("source"));
                else
                {
                    go = new GameObject();
                    SceneManager.MoveGameObjectToScene(go, info.Scene);
                }
                if (go.transform.parent != (parent == null ? null : parent.transform)) go.transform.SetParent(parent.transform, false);
                Register(info, n.Str("id"), go);
                SetComponents(info, op, n.Str("id"), go, n.List("c"));
                fresh.Add(n);
            }
            // Parts of the prefab that the creator had already deleted from their instance.
            foreach (var extra in parts.Values) if (extra != null) Object.DestroyImmediate(extra);
            // Values go in after every object exists, so references between the new objects resolve.
            foreach (var n in fresh)
            {
                var go = Find(info, n.Str("id"));
                SetValues(info, op, n.Str("id"), go, n.List("c"));
                go.transform.SetSiblingIndex((int)n.Long("i"));
                place[n.Str("id")] = Place(go);
            }
        }

        void ApplyDestroy(SceneInfo info, JObj op)
        {
            info.Deferred.RemoveAll(d => d.Str("o") == op.Str("o"));
            var go = Target(info, op);
            if (go == null) return;
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                // Otherwise undoing an older edit of ours would bring the object back in this editor only.
                foreach (var c in Components(t.gameObject)) Undo.ClearUndo(c.Value);
                var id = IdOf(t.gameObject);
                if (id == null) continue;
                info.Objects.Remove(id);
                ids.Remove(Key(t.gameObject));
            }
            Object.DestroyImmediate(go);
            EditorSceneManager.MarkSceneDirty(info.Scene);
        }

        void ApplyStruct(SceneInfo info, JObj op, bool remote)
        {
            if (remote && Overruled("struct", op.Str("o"))) return;
            var go = Target(info, op);
            if (go == null) return;
            info.Deferred.RemoveAll(d => d != op && d.Str("k") == "struct" && d.Str("o") == op.Str("o"));
            SetComponents(info, op, IdOf(go), go, op.List("c"));
            SetValues(info, op, IdOf(go), go, op.List("c"));
        }

        void ApplyMove(SceneInfo info, JObj op, bool remote)
        {
            if (remote && Overruled("move", op.Str("o"))) return;
            var go = Target(info, op);
            if (go == null) return;
            var parent = op.Str("p") == "" ? null : Find(info, op.Str("p"));
            if (parent == null && op.Str("p") != "") return;
            // Two people can each drag one object into the other. Unity refuses the loop and the second move is dropped.
            if (parent != null && parent.transform.IsChildOf(go.transform)) return;
            go.transform.SetParent(parent == null ? null : parent.transform, false);
            go.transform.SetSiblingIndex((int)op.Long("i"));
            place[IdOf(go)] = Place(go);
            ApplyValues(info, op, IdOf(go), go, op.Str("c"), op.Obj("v"));
        }

        void ApplyOrder(SceneInfo info, JObj op)
        {
            var i = 0;
            foreach (var id in op.List("ids"))
            {
                var go = id is string s ? Find(info, s) : null;
                if (go != null) go.transform.SetSiblingIndex(i++);
            }
            place[info.Id + op.Str("o") + "/order"] = string.Join(",", op.List("ids"));
            EditorSceneManager.MarkSceneDirty(info.Scene);
        }

        void ApplyProps(SceneInfo info, JObj op, bool remote)
        {
            var values = new JObj();
            foreach (var v in op.Obj("v")) values[v.Key] = v.Value;
            if (remote)
                foreach (var mine in outbox)
                    if (mine.Str("k") == "props" && mine.Str("o") == op.Str("o") && mine.Str("c") == op.Str("c"))
                        foreach (var p in mine.Obj("v").Keys) values.Remove(p);
            var go = Target(info, op);
            if (go != null) ApplyValues(info, op, op.Str("o"), go, op.Str("c"), values);
        }

        void SetComponents(SceneInfo info, JObj op, string id, GameObject go, List<object> list)
        {
            var wanted = new Dictionary<string, int>();
            foreach (JObj c in list)
            {
                var key = c.Str("k");
                if (key == ObjectComponent) continue;
                var type = key.Substring(0, key.LastIndexOf('#'));
                wanted.TryGetValue(type, out var n);
                wanted[type] = n + 1;
            }
            var missing = new HashSet<string>();
            foreach (var w in wanted)
            {
                var type = Types.Find(w.Key);
                if (type == null || !typeof(Component).IsAssignableFrom(type)) { missing.Add(w.Key); continue; }
                for (var have = Count(go, type); have < w.Value; have++)
                    if (go.AddComponent(type) == null) break;
            }
            var present = go.GetComponents<Component>();
            for (var i = present.Length - 1; i >= 0; i--)
            {
                var c = present[i];
                if (c == null || c is Transform) continue;
                wanted.TryGetValue(Types.Name(c.GetType()), out var n);
                if (Count(go, c.GetType()) > n) Object.DestroyImmediate(c);
            }
            shape[id] = Shape(go);
            EditorSceneManager.MarkSceneDirty(info.Scene);
            if (missing.Count == 0) return;
            // The script is probably still compiling here. Keep the component list until it exists, but only the values
            // of the missing components, so that retrying does not turn back newer edits to the others.
            var rest = new List<object>();
            foreach (JObj c in list)
            {
                var key = c.Str("k");
                var wait = key != ObjectComponent && missing.Contains(key.Substring(0, key.LastIndexOf('#')));
                var values = new JObj();
                if (wait) foreach (var v in c.Obj("v")) values[v.Key] = v.Value;
                rest.Add(new JObj { ["k"] = key, ["v"] = values });
            }
            info.Deferred.Add(new JObj { ["a"] = op.Str("a"), ["n"] = op.Long("n"), ["s"] = info.Id, ["k"] = "struct", ["o"] = id, ["c"] = rest });
        }

        static int Count(GameObject go, Type type) => go.GetComponents(type).Count(c => c != null && c.GetType() == type);

        void SetValues(SceneInfo info, JObj op, string id, GameObject go, List<object> list)
        {
            foreach (JObj c in list) ApplyValues(info, op, id, go, c.Str("k"), c.Obj("v"));
        }

        void ApplyValues(SceneInfo info, JObj op, string id, GameObject go, string component, JObj values)
        {
            foreach (var d in info.Deferred)
                if (d.Str("k") == "props" && d.Str("o") == id && d.Str("c") == component)
                    foreach (var p in values.Keys) d.Obj("v").Remove(p);
            info.Deferred.RemoveAll(d => d.Str("k") == "props" && d.Obj("v").Count == 0);

            var target = FindComponent(go, component);
            if (target == null)
            {
                foreach (var d in info.Deferred)
                    if (d.Str("k") == "struct" && d.Str("o") == id)
                        foreach (JObj c in d.List("c"))
                            if (c.Str("k") == component) foreach (var v in values) c.Obj("v")[v.Key] = v.Value;
                return;
            }
            var unresolved = PropertyCodec.Write(target, values, EncodeSceneObject, text => DecodeSceneObject(info, text));
            Remember(IdOf(go) ?? id, component, target);
            EditorSceneManager.MarkSceneDirty(info.Scene);
            if (unresolved.Count > 0)
                info.Deferred.Add(new JObj { ["a"] = op.Str("a"), ["n"] = op.Long("n"), ["s"] = info.Id, ["k"] = "props", ["o"] = id, ["c"] = component, ["v"] = unresolved });
        }

        // ---------- Reloading a scene a friend saved ----------

        public static HashSet<string> OpenPaths()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < SceneManager.sceneCount; i++) set.Add(SceneManager.GetSceneAt(i).path);
            return set;
        }

        public void Reload(string path)
        {
            var scene = SceneManager.GetSceneByPath(path);
            if (!scene.IsValid() || !scene.isLoaded || !System.IO.File.Exists(path)) return;
            var info = InfoFor(scene);
            var selected = info == null ? new List<string>() : Selection.gameObjects.Where(g => g.scene == scene).Select(IdOf).Where(i => i != null).ToList();
            scene = ReloadFile(scene);

            info = InfoFor(scene);
            if (info != null && selected.Count > 0)
                Selection.objects = selected.Select(i => (Object)Find(info, i)).Where(o => o != null).ToArray();
        }

        static Scene ReloadFile(Scene scene)
        {
            var path = scene.path;
            var wasActive = SceneManager.GetActiveScene() == scene;
            if (SceneManager.sceneCount == 1) scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            else
            {
                var next = SceneManager.GetSceneAt(SceneManager.sceneCount - 1) == scene ? default : SceneAfter(scene);
                EditorSceneManager.CloseScene(scene, true);
                scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                if (next.IsValid()) EditorSceneManager.MoveSceneBefore(scene, next);
                if (wasActive) SceneManager.SetActiveScene(scene);
            }
            return scene;
        }

        static Scene SceneAfter(Scene scene)
        {
            for (var i = 0; i < SceneManager.sceneCount - 1; i++)
                if (SceneManager.GetSceneAt(i) == scene) return SceneManager.GetSceneAt(i + 1);
            return default;
        }

        /// <summary>
        /// Edits made outside a session have no history to merge, so a session always starts from the scene files.
        /// Unsaved scenes are copied to the Conflicts folder before they are loaded again.
        /// </summary>
        public static void StartFromSavedScenes(string conflictsDir)
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || !scene.isDirty || string.IsNullOrEmpty(scene.path)) continue;
                var folder = conflictsDir + "/" + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss.fff");
                System.IO.Directory.CreateDirectory(folder);
                if (!EditorSceneManager.SaveScene(scene, folder + "/" + scene.name + ".unity", true))
                    throw new Exception("Could not back up the unsaved scene " + scene.name + ". Save it and try again.");
                Session.Say("Unsaved changes in " + scene.name + " were copied to the Conflicts folder");
                ReloadFile(scene);
            }
        }

        /// <summary>Scenes in this session with edits that are not in their file yet.</summary>
        public List<Scene> UnsavedScenes() => scenes.Values.Select(s => s.Scene).Where(s => s.IsValid() && s.isDirty).ToList();

        // ---------- Assets ----------

        void AssetDirty(GUID guid) => dirtyAssets[AssetDatabase.GUIDToAssetPath(guid)] = EditorApplication.timeSinceStartup;

        /// <summary>Saves edited materials and other assets shortly after the last change, so friends see them too.</summary>
        public void SaveDirtyAssets()
        {
            if (dirtyAssets.Count == 0 || !Editing) return;
            foreach (var path in dirtyAssets.Where(d => EditorApplication.timeSinceStartup - d.Value > 0.7).Select(d => d.Key).ToList())
            {
                dirtyAssets.Remove(path);
                if (!ProjectPath.IsShared(path)) continue;
                foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (o != null && EditorUtility.IsDirty(o)) { AssetDatabase.SaveAssetIfDirty(o); break; }
                client.Kick();
            }
        }

        // ---------- Presence ----------

        public List<object> SelectedIds()
        {
            return Selection.gameObjects.Take(20).Where(g => InfoFor(g.scene) != null).Select(g => (object)IdOf(g)).Where(i => i != null).ToList();
        }

        public string ActiveSceneId => InfoFor(SceneManager.GetActiveScene())?.Id ?? "";

        public GameObject FindInScene(string sceneId, string id) => scenes.TryGetValue(sceneId, out var info) ? Find(info, id) : null;

        public bool AllReady => scenes.Values.All(s => s.Ready) && outbox.Count == 0;
    }
}
