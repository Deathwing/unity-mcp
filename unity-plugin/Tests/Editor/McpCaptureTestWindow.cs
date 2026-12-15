// McpCaptureTestWindow — a throwaway EditorWindow for EditorWindowCaptureTests:
// paints a red left half and a blue right half so a capture can be checked
// for real content (non-uniform, both colours present).

#if UNITY_EDITOR

using UnityEditor;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class McpCaptureTestWindow : EditorWindow
    {
        public static readonly Color Left = new Color(0.9f, 0.1f, 0.1f, 1f);
        public static readonly Color Right = new Color(0.1f, 0.2f, 0.9f, 1f);

        public static readonly Color Top = new Color(0.1f, 0.85f, 0.2f, 1f);

        private void OnGUI()
        {
            var w = position.width;
            var h = position.height;
            var band = h / 4;
            // Green band on top (orientation check), red left / blue right below.
            EditorGUI.DrawRect(new Rect(0, 0, w, band), Top);
            EditorGUI.DrawRect(new Rect(0, band, w / 2, h - band), Left);
            EditorGUI.DrawRect(new Rect(w / 2, band, w - w / 2, h - band), Right);
        }
    }
}

#endif
