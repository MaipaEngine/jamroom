using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Jamroom
{
    sealed class JamroomWindow : EditorWindow
    {
        string code = "", error = "";
        int port = Invite.DefaultPort;
        Vector2 scroll;

        [MenuItem("Window/Jamroom")]
        static void Open() => GetWindow<JamroomWindow>("Jamroom").minSize = new Vector2(300, 320);

        void OnEnable()
        {
            Session.Changed += Repaint;
            if (code == "") code = Session.LastCode;
        }

        void OnDisable() => Session.Changed -= Repaint;

        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.Space();
            if (Session.Running) DrawSession();
            else DrawStart();
            if (error != "") EditorGUILayout.HelpBox(error, MessageType.Error);
            EditorGUILayout.EndScrollView();
        }

        void DrawStart()
        {
            Session.UserName = EditorGUILayout.TextField("Your name", Session.UserName);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(Session.UserName) || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Start a session", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Shares this project with friends you invite.", EditorStyles.wordWrappedLabel);
                port = Mathf.Clamp(EditorGUILayout.IntField("Port", port), 1, 65535);
                Session.PublicAddress = EditorGUILayout.TextField(new GUIContent("Public address", "Only for friends outside your network. Your public IP or a host name, with the port above forwarded to this computer."), Session.PublicAddress);
                if (GUILayout.Button("Host this project", GUILayout.Height(28)))
                    Try(() => { if (UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) Session.StartHosting(port); });

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Join a session", EditorStyles.boldLabel);
                code = EditorGUILayout.TextField("Invite code", code);
                if (GUILayout.Button("Join", GUILayout.Height(28))) Try(Join);
            }
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox("Everyone in a session can run code on everyone else's computer, because editor scripts and plugins are shared. Only play with people you trust.", MessageType.Warning);
        }

        void Join()
        {
            if (!Invite.TryParse(code, out var invite)) throw new Exception("That is not a Jamroom invite code.");
            var share = true;
            if (!SyncClient.KnowsRoom(Session.StateDir, invite))
            {
                var choice = EditorUtility.DisplayDialogComplex("Join this session?",
                    "This project will be changed to match the session, and scripts from the other members will run on your computer. Only join people you trust.\n\n" +
                    "What should happen to files that only this project has? Replaced and set-aside files are kept in Library/Jamroom/Conflicts.",
                    "Set mine aside", "Cancel", "Add mine to the session");
                if (choice == 1) return;
                share = choice == 2;
            }
            if (UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) Session.Join(invite, share);
        }

        void DrawSession()
        {
            var client = Session.Client;
            client.GetProgress(out var files, out var bytes, out var uploads);
            var status = client.State == SyncState.Online ? "In sync"
                : client.State == SyncState.Syncing ? "Syncing"
                : client.State == SyncState.Connecting ? "Connecting" : "Reconnecting";
            if (files > 0) status = "Receiving " + files + " files" + (bytes > 0 ? ", " + EditorUtility.FormatBytes(bytes) + " left" : "");
            else if (uploads > 0) status = "Sending " + uploads + " files";
            if (EditorApplication.isPlaying) status += " (changes wait until you leave Play mode)";
            EditorGUILayout.LabelField(Session.Hosting ? "Hosting" : "Joined", EditorStyles.boldLabel);
            if (client.WaitingForOwner) status = "Waiting for the host to finish sharing the project";
            EditorGUILayout.LabelField(status, EditorStyles.wordWrappedLabel);
            if (client.LastError != "") EditorGUILayout.HelpBox(client.LastError, MessageType.Warning);

            if (client.HeldDeletes > 0)
            {
                EditorGUILayout.HelpBox(client.HeldDeletes + " files disappeared from this project at once. Delete them for everyone?", MessageType.Warning);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Bring them back")) client.UndoDeletes();
                    if (GUILayout.Button("Delete for everyone")) client.ConfirmDeletes();
                }
            }

            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Copy invite code", GUILayout.Height(24)))
                {
                    EditorGUIUtility.systemCopyBuffer = Session.InviteCode();
                    ShowNotification(new GUIContent("Invite copied. Treat it like a password."));
                }
                if (Session.Hosting && GUILayout.Button("New code", GUILayout.Height(24), GUILayout.Width(80))
                    && EditorUtility.DisplayDialog("Make a new invite code?", "Everyone is disconnected and the old code stops working.", "Make new code", "Cancel"))
                    Try(Session.ResetInvite);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Friends", EditorStyles.boldLabel);
            if (Session.Friends.Count == 0) EditorGUILayout.LabelField("Nobody else is here yet.");
            foreach (var f in Session.Friends.Values)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUI.DrawRect(GUILayoutUtility.GetRect(10, 10, GUILayout.Width(10)), f.Color);
                    var scene = f.Scene == "" ? "" : Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(f.Scene));
                    EditorGUILayout.LabelField(f.Name + (scene == "" ? "" : " in " + scene));
                    using (new EditorGUI.DisabledScope(!f.HasCamera))
                        if (GUILayout.Button("Go to", GUILayout.Width(60))) PresenceView.LookFrom(f);
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Activity", EditorStyles.boldLabel);
            for (var i = Session.Activity.Count - 1; i >= Math.Max(0, Session.Activity.Count - 12); i--)
                EditorGUILayout.LabelField(Session.Activity[i], EditorStyles.wordWrappedMiniLabel);

            EditorGUILayout.Space();
            if (Directory.Exists(client.ConflictsDir) && GUILayout.Button("Show Conflicts folder")) EditorUtility.RevealInFinder(client.ConflictsDir);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
                if (GUILayout.Button(new GUIContent(Session.Hosting ? "Save scenes and stop hosting" : "Save scenes and leave"))) Session.Stop();
        }

        void Try(Action action)
        {
            error = "";
            try { action(); }
            catch (Exception e) { error = e.Message; }
            GUIUtility.ExitGUI();
        }
    }
}
