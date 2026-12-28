// Test-only remote control. run_e2e.py copies it into the package inside throwaway projects.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Jamroom
{
    [InitializeOnLoad]
    static class E2EDriver
    {
        static readonly string Dir = Environment.GetEnvironmentVariable("JAMROOM_E2E");
        static bool quit, spawning;

        static E2EDriver()
        {
            if (string.IsNullOrEmpty(Dir)) return;
            EditorApplication.update += Poll;
            LiveScenes.Trace = m => File.AppendAllText(Path.Combine(Dir, "trace"), DateTime.Now.ToString("ss.fff ") + m + "\n");
        }

        static void StopFirst()
        {
            EditorApplication.update -= StopFirst;
            EditorApplication.ExitPlaymode();
            File.AppendAllText(Path.Combine(Dir, "trace"), "stopping: isPlaying=" + EditorApplication.isPlaying + " orWillChange=" + EditorApplication.isPlayingOrWillChangePlaymode + "\n");
        }

        static void Poll()
        {
            if (quit) EditorApplication.Exit(0);
            if (spawning)
            {
                // Like a real game: things keep appearing up to the very end of the playtest.
                if (EditorApplication.isPlaying) new GameObject("Blood");
                else spawning = false;
            }
            var file = Path.Combine(Dir, "cmd");
            if (!File.Exists(file) || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            string[] c;
            try { c = File.ReadAllLines(file); File.Delete(file); } catch (IOException) { return; }
            string result;
            try { result = "ok " + Run(c); } catch (Exception e) { result = "error " + e; }
            File.WriteAllText(Path.Combine(Dir, "tmp"), result);
            File.Move(Path.Combine(Dir, "tmp"), Path.Combine(Dir, "out"));
        }

        static GameObject G(string name) => SceneManager.GetActiveScene().GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Transform>(true)).First(t => t.name == name).gameObject;

        static string Run(string[] c)
        {
            Undo.IncrementCurrentGroup();
            switch (c[0])
            {
                case "host": Session.UserName = "Host"; Session.StartHosting(int.Parse(c[1])); return Session.InviteCode();
                case "join": Session.UserName = "Guest"; Invite.TryParse(c[1], out var i); Session.Join(i, false); return "";
                case "status":
                    if (!Session.Running) return "stopped";
                    Session.Client.GetProgress(out var f, out _, out var u);
                    return Session.Client.State + " wants=" + f + " sends=" + u + " ready=" + (Session.Live?.AllReady ?? false) + " friends=" + Session.Friends.Count + " err=" + Session.Client.LastError;
                case "new-scene":
                    var s = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    EditorSceneManager.SaveScene(s, c[1]); return "";
                case "open": EditorSceneManager.OpenScene(c[1]); return "";
                case "save": EditorSceneManager.SaveOpenScenes(); return "";
                case "cube": { var g = GameObject.CreatePrimitive(PrimitiveType.Cube); g.name = c[1]; Undo.RegisterCreatedObjectUndo(g, "c"); return ""; }
                case "silent-cube": { var g = GameObject.CreatePrimitive(PrimitiveType.Cube); g.name = c[1]; return ""; }
                case "silent-destroy": Object.DestroyImmediate(G(c[1])); return "";
                case "pos": { var t = G(c[1]).transform; Undo.RecordObject(t, "m"); t.position = new Vector3(float.Parse(c[2]), float.Parse(c[3]), float.Parse(c[4])); return ""; }
                case "rename": { var g = G(c[1]); Undo.RecordObject(g, "r"); g.name = c[2]; return ""; }
                case "parent": Undo.SetTransformParent(G(c[1]).transform, c[2] == "" ? null : G(c[2]).transform, "p"); return "";
                case "add": Undo.AddComponent(G(c[1]), TypeCache.GetTypesDerivedFrom<Component>().First(t => t.Name == c[2])); return "";
                case "remove": Undo.DestroyObjectImmediate(G(c[1]).GetComponent(c[2])); return "";
                case "destroy": Undo.DestroyObjectImmediate(G(c[1])); return "";
                case "undo": Undo.PerformUndo(); return "";
                case "set":
                {
                    var so = new SerializedObject(G(c[1]).GetComponent(c[2]));
                    var p = so.FindProperty(c[3]);
                    if (p.propertyType == SerializedPropertyType.ObjectReference) p.objectReferenceValue = c[4].StartsWith("Assets/") ? AssetDatabase.LoadAssetAtPath<Object>(c[4]) : (Object)G(c[4]).transform;
                    else if (p.propertyType == SerializedPropertyType.String) p.stringValue = c[4];
                    else if (p.propertyType == SerializedPropertyType.ArraySize) p.intValue = int.Parse(c[4]);
                    else if (p.propertyType == SerializedPropertyType.Float) p.floatValue = float.Parse(c[4]);
                    else p.intValue = int.Parse(c[4]);
                    so.ApplyModifiedProperties(); return "";
                }
                case "material": AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), c[1]); return "";
                case "color": { var m = AssetDatabase.LoadAssetAtPath<Material>(c[1]); Undo.RecordObject(m, "c"); m.color = new Color(float.Parse(c[2]), 0, 0, 1); EditorUtility.SetDirty(m); return ""; }
                case "get-color": return AssetDatabase.LoadAssetAtPath<Material>(c[1]).color.r.ToString("0.00");
                case "prefab": PrefabUtility.SaveAsPrefabAsset(G(c[1]), c[2]); return "";
                case "spawn": { var g = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(c[1])); g.name = c[2]; Undo.RegisterCreatedObjectUndo(g, "s"); return ""; }
                case "is-prefab": return PrefabUtility.IsAnyPrefabInstanceRoot(G(c[1])).ToString();
                case "order": { var t = G(c[1]).transform; Undo.SetSiblingIndex(t, int.Parse(c[2]), "o"); return ""; }
                case "select": Selection.activeGameObject = G(c[1]); return "";
                case "selected": return Selection.activeGameObject == null ? "" : Selection.activeGameObject.name;
                case "friend-selection": return string.Join(",", Session.Friends.Values.SelectMany(x => x.Selection.Select(id => Session.Live.FindInScene(x.Scene, id)?.name)));
                case "refresh": AssetDatabase.Refresh(); return "";
                case "play": EditorApplication.EnterPlaymode(); return "";
                case "stop":
                    // Ahead of Jamroom's own update, which then runs while the game is on its way out, as it can with the real button.
                    EditorApplication.update = StopFirst + EditorApplication.update;
                    return "";
                case "play-reload":
                    EditorSettings.enterPlayModeOptionsEnabled = c[1] == "off";
                    EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
                    return "";
                case "spawning": spawning = true; return "";
                case "silent-pos": G(c[1]).transform.position = new Vector3(float.Parse(c[2]), float.Parse(c[3]), float.Parse(c[4])); return "";
                case "playing": return EditorApplication.isPlaying.ToString();
                case "has-type": return (TypeCache.GetTypesDerivedFrom<Component>().Any(t => t.Name == c[1])).ToString();
                case "define": return PlayerSettings.productName;
                case "dirty": return SceneManager.GetActiveScene().isDirty.ToString();
                case "leave": Session.Stop(); return "";
                case "dump": return Dump();
                case "activity": return string.Join(" / ", Session.Activity);
                case "window": EditorWindow.GetWindow<JamroomWindow>("Jamroom").position = new Rect(120, 120, 360, 460); return "";
                case "shot":
                {
                    var w = EditorWindow.GetWindow<JamroomWindow>("Jamroom");
                    var scale = EditorGUIUtility.pixelsPerPoint;
                    int width = (int)(w.position.width * scale), height = (int)(w.position.height * scale);
                    var t = new Texture2D(width, height);
                    t.SetPixels(UnityEditorInternal.InternalEditorUtility.ReadScreenPixel(w.position.position, width, height));
                    File.WriteAllBytes(c[1], t.EncodeToPNG());
                    return "";
                }
                case "quit": quit = true; return "";
            }
            throw new Exception("unknown " + c[0]);
        }

        static string PathOf(Object o)
        {
            var t = o is Component c ? c.transform : ((GameObject)o).transform;
            var p = o.GetType().Name;
            for (; t != null; t = t.parent) p = t.GetSiblingIndex() + "/" + p;
            return p;
        }

        static string Dump()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var r in SceneManager.GetActiveScene().GetRootGameObjects())
                foreach (var t in r.GetComponentsInChildren<Transform>(true))
                    foreach (var o in new Object[] { t.gameObject }.Concat(t.GetComponents<Component>().Where(x => x != null)))
                        sb.Append(PathOf(o)).Append(' ').Append(t.name).Append(' ').Append(Json.Write(PropertyCodec.Read(o, PathOf))).Append('\n');
            return sb.ToString();
        }
    }
}
