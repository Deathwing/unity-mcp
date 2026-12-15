// AuthoringUndoScope — collapses every Undo operation a tool registers while
// it runs into ONE editor undo step, so a single tool call reverts with a
// single Ctrl+Z. Only scene/object mutations registered through the Undo API
// (Undo.RecordObject, RegisterCreatedObjectUndo, AddComponent, SetTransformParent,
// SerializedObject.ApplyModifiedProperties) take part; AssetDatabase writes,
// package changes and settings are NOT undoable — say so in the tool
// description instead of relying on this.
//
// Failure handling is central: ToolRegistry.Execute opens a group of its own
// before every non-read-only call and, when the call returns an error envelope
// (or throws), reverts everything registered since — including what was done
// inside this scope, which nests in that group. Tools therefore validate first
// and only need this scope for the one-step collapse; non-undoable side effects
// (asset files, folders) must still happen after validation.

#if UNITY_EDITOR

using System;

using UnityEditor;

namespace UnityMCP
{
    internal sealed class AuthoringUndoScope : IDisposable
    {
        private readonly int _group;
        private bool _disposed;

        public AuthoringUndoScope(string name)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(name);
            _group = Undo.GetCurrentGroup();
            LastOpenedGroup = _group;
        }

        /// <summary>The undo group of the most recently opened scope (ToolRegistry leaves those steps' names alone).</summary>
        internal static int LastOpenedGroup { get; private set; } = -1;

        public int Group => _group;

        /// <summary>Revert everything registered since the scope opened (used by batch on failure).</summary>
        public void Revert()
        {
            Undo.RevertAllDownToGroup(_group);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Undo.CollapseUndoOperations(_group);
        }
    }
}

#endif
