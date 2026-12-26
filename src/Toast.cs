using System.Collections.Generic;
using UnityEngine;

namespace Regraphiced
{
    // Short notices in the corner. The game's own message list does not exist in the main menu.
    class Toast : MonoBehaviour
    {
        static Toast main;
        static readonly Queue<string> queue = new Queue<string>();
        float until;
        GUIStyle style;

        // Main thread only.
        internal static void Show(string text)
        {
            Plugin.Log.LogInfo("toast: " + text);
            queue.Enqueue(text);
            if (main != null) main.enabled = true;
        }

        void Awake() => main = this;

        void OnGUI()
        {
            if (queue.Count == 0) { enabled = false; return; }
            // Wait out logos and loading screens, where nobody would see it.
            if (uGUI_MainMenu.main == null && Player.main == null || WaitScreen.IsWaiting) return;
            float now = Time.realtimeSinceStartup, h = Screen.height;
            if (until == 0) until = now + 9;
            if (queue.Count > 1) until = Mathf.Min(until, now + 2);   // newer news is waiting
            if (now > until) { queue.Dequeue(); until = 0; return; }
            if (style == null)
            {
                style = new GUIStyle(GUI.skin.box) { wordWrap = true, alignment = TextAnchor.MiddleLeft };
                style.normal.background = Texture2D.whiteTexture;
                style.normal.textColor = Color.white;
            }
            style.fontSize = (int)(h / 54);
            int pad = (int)(h / 70);
            style.padding = new RectOffset(pad, pad, pad, pad);
            float w = h * 0.5f, tall = style.CalcHeight(new GUIContent(queue.Peek()), w);
            float fade = Mathf.Clamp01(Mathf.Min(until - now, now - until + 9) * 3);
            GUI.backgroundColor = new Color(0.03f, 0.27f, 0.45f, 0.92f * fade);
            GUI.contentColor = new Color(1, 1, 1, fade);
            GUI.Label(new Rect(Screen.width - w - h * 0.03f, h * 0.06f, w, tall), queue.Peek(), style);
        }
    }
}
