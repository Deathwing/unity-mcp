// RecorderHelper — the play-mode frame hook for the editor's `record` tool.
//
// It has to live in a runtime assembly: Unity refuses AddComponent for
// MonoBehaviours compiled into Editor-only assemblies. The whole class is
// compiled for the Editor only (and UnityMCP.Runtime itself is stripped from
// release builds), so it never reaches a player.
//
// The editor-side session creates it on a HideAndDontSave + DontDestroyOnLoad
// GameObject and destroys it on stop / play-mode exit / domain reload, so
// nothing is ever left in a scene. A WaitForEndOfFrame coroutine reports each
// frame after it (Game view incl. overlay UI) has rendered; when end-of-frame
// never fires (seen in some -batchmode setups) LateUpdate takes over after 5
// frames. The file name must match the class name (MonoScript lookup).

#if UNITY_EDITOR

using System;
using System.Collections;

using UnityEngine;

namespace UnityMCP.Runtime
{
    [AddComponentMenu("")]
    public sealed class RecorderHelper : MonoBehaviour
    {
        public const string EndOfFrameHook = "endOfFrame";
        public const string LateUpdateHook = "lateUpdate";
        private const int LateUpdateFallbackFrames = 5;

        /// <summary>Called once per rendered frame with the hook name (endOfFrame | lateUpdate).</summary>
        public Action<string> Frame;
        /// <summary>Called when the helper is destroyed by anything other than its owner.</summary>
        public Action<RecorderHelper> Destroyed;

        private bool _eofSeen;
        private int _framesWithoutEof;

        private void OnEnable()
        {
            StartCoroutine(EndOfFrameLoop());
        }

        private IEnumerator EndOfFrameLoop()
        {
            var wait = new WaitForEndOfFrame();
            while (true)
            {
                yield return wait;
                _eofSeen = true;
                _framesWithoutEof = 0;
                Frame?.Invoke(EndOfFrameHook);
            }
        }

        private void LateUpdate()
        {
            if (Frame == null || _eofSeen) return;
            if (++_framesWithoutEof > LateUpdateFallbackFrames) Frame(LateUpdateHook);
        }

        /// <summary>Owner-initiated teardown: drop callbacks so OnDestroy stays silent.</summary>
        public void Detach()
        {
            Frame = null;
            Destroyed = null;
        }

        private void OnDestroy()
        {
            var d = Destroyed;
            Frame = null;
            Destroyed = null;
            d?.Invoke(this);
        }
    }
}

#endif
