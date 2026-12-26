using UnityEditor;
using UnityEngine;

namespace Jamroom
{
    /// <summary>Draws where friends are looking and what they have selected in the Scene view.</summary>
    [InitializeOnLoad]
    static class PresenceView
    {
        static GUIStyle label;

        static PresenceView() => SceneView.duringSceneGui += Draw;

        static void Draw(SceneView view)
        {
            if (!Session.Running || Event.current.type != EventType.Repaint) return;
            if (label == null) label = new GUIStyle(EditorStyles.boldLabel) { alignment = TextAnchor.MiddleCenter };
            foreach (var f in Session.Friends.Values)
            {
                if (f.Scene == "" || f.Scene != Session.Live.ActiveSceneId) continue;
                Handles.color = f.Color;
                label.normal.textColor = f.Color;
                if (f.HasCamera)
                {
                    var size = HandleUtility.GetHandleSize(f.Position) * 0.35f;
                    Handles.ConeHandleCap(0, f.Position, f.Rotation * Quaternion.Euler(0, 180, 0), size, EventType.Repaint);
                    Handles.Label(f.Position + Vector3.up * size * 1.5f, f.Name, label);
                }
                foreach (var id in f.Selection)
                {
                    var go = Session.Live.FindInScene(f.Scene, id);
                    if (go == null) continue;
                    var bounds = new Bounds(go.transform.position, Vector3.one * 0.2f);
                    if (go.TryGetComponent<Renderer>(out var r)) bounds = r.bounds;
                    Handles.DrawWireCube(bounds.center, bounds.size * 1.02f);
                    Handles.Label(bounds.center + Vector3.up * bounds.extents.y * 1.1f, f.Name, label);
                }
            }
        }

        public static void LookFrom(Friend f)
        {
            var view = SceneView.lastActiveSceneView;
            if (view != null && f.HasCamera) view.LookAt(f.Pivot, f.Rotation, f.Size);
        }
    }
}
