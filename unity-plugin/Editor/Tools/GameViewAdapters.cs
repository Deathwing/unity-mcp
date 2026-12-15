#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Unity has no public resolution menu API. Keep the two known private
    // layouts here and let missing members fail before changing the view.
    internal abstract class GameViewAdapter
    {
        internal abstract string WindowId { get; }
        internal abstract bool Simulator { get; }
        internal abstract ViewState Read();
        internal abstract void Select(int index, int rotation);
        internal virtual void CheckTemporarySize() { }
        internal abstract object Create(int width, int height, string label);
        internal abstract void Append(object preset);
        internal abstract void Remove(int index);

        internal sealed class ViewState
        {
            internal object Group;
            internal string GroupName;
            internal object[] Items;
            internal Map[] Rows;
            internal int Index, Rotation;
            internal Map Actual = new Map();
        }
    }

    internal sealed class EditorGameView : GameViewAdapter
    {
        internal const string GameType = "UnityEditor.GameView";
        internal const string SimulatorType = "UnityEditor.DeviceSimulation.SimulatorWindow";
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        readonly EditorWindow window;
        object group, main, ui;
        MethodInfo select, append, remove;
        PropertyInfo rotate, device;
        internal override string WindowId => ToolRegistry.GetObjectId(window);
        internal override bool Simulator => window.GetType().FullName == SimulatorType;

        internal EditorGameView(EditorWindow window) { this.window = window; }

        static PropertyInfo Property(Type t, string name) =>
            t.GetProperty(name, Flags) ?? throw new MissingMemberException(t.FullName, name);

        static object Get(object obj, string name) => Property(obj.GetType(), name).GetValue(obj);

        static object Field(object obj, string name) =>
            obj.GetType().GetField(name, Flags)?.GetValue(obj)
            ?? throw new MissingMemberException(obj.GetType().FullName, name);

        static MethodInfo Method(Type t, string name, params Type[] args) =>
            t.GetMethod(name, Flags, null, args, null) ?? throw new MissingMethodException(t.FullName, name);

        internal override ViewState Read()
        {
            if (!window || EditorWindowCapture.GetHost(window) == null)
                throw new InvalidOperationException("The selected tab was closed.");
            if (Simulator) return ReadSimulator();

            var sizes = window.GetType().Assembly.GetType("UnityEditor.GameViewSizes", true);
            group = Get(Property(sizes, "instance").GetValue(null), "currentGroup");
            var type = group.GetType();
            var size = Method(type, "GetGameViewSize", typeof(int));
            var custom = Method(type, "IsCustomSize", typeof(int));
            select = Method(window.GetType(), "SizeSelectionCallback", typeof(int), typeof(object));
            append = Method(type, "AddCustomSize", size.ReturnType);
            remove = Method(type, "RemoveCustomSize", typeof(int));
            int count = (int)Method(type, "GetTotalCount").Invoke(group, null);
            var view = new ViewState {
                Group = group, GroupName = Property(window.GetType(), "currentSizeGroupType").GetValue(null).ToString(),
                Index = (int)Get(window, "selectedSizeIndex"), Rows = new Map[count], Items = new object[count]
            };
            for (int i = 0; i < count; i++)
            {
                object entry = view.Items[i] = size.Invoke(group, new object[] { i });
                view.Rows[i] = new Map {
                    ["index"] = i, ["label"] = Get(entry, "displayText"), ["kind"] = Get(entry, "sizeType").ToString(),
                    ["width"] = Get(entry, "width"), ["height"] = Get(entry, "height"),
                    ["custom"] = custom.Invoke(group, new object[] { i })
                };
            }
            var render = (Vector2)Get(window, "targetRenderSize");
            view.Actual = new Map { ["width"] = render.x, ["height"] = render.y };
            return view;
        }

        ViewState ReadSimulator()
        {
            main = Field(window, "m_Main");
            ui = Field(main, "m_UserInterface");
            device = Property(main.GetType(), "deviceIndex");
            rotate = Property(ui.GetType(), "Rotation");
            if (!rotate.CanWrite || !device.CanWrite)
                throw new MissingMemberException("Simulator rotation or device setter is unavailable.");
            var devices = (Array)Get(main, "devices");
            var screen = Get(main, "ScreenSimulation");
            var view = new ViewState {
                Group = main, GroupName = "Simulator", Items = devices.Cast<object>().ToArray(),
                Rows = new Map[devices.Length], Index = (int)device.GetValue(main),
                Rotation = (int)rotate.GetValue(ui),
                Actual = new Map { ["width"] = Get(screen, "width"), ["height"] = Get(screen, "height"),
                    ["orientation"] = Get(screen, "orientation").ToString(), ["screenIndex"] = Field(main, "m_ScreenIndex") }
            };
            for (int i = 0; i < devices.Length; i++)
                view.Rows[i] = new Map { ["index"] = i, ["label"] = Field(Field(view.Items[i], "deviceInfo"), "friendlyName") };
            return view;
        }

        internal override void Select(int index, int rotation)
        {
            if (Simulator)
            {
                if ((int)device.GetValue(main) != index) device.SetValue(main, index);
                if ((int)rotate.GetValue(ui) != rotation) rotate.SetValue(ui, rotation);
            }
            else select.Invoke(window, new object[] { index, null });
            window.Repaint();
        }

        // Custom sizes are shared by all Game tabs. Never remove a size
        // another tab could be using or shift the index of a later preset.
        internal override void CheckTemporarySize()
        {
            if (EditorWindowCapture.OpenWindows().Any(w => w != window && w.GetType().FullName == GameType))
                throw new InvalidOperationException("Temporary sizes require a single Game tab.");
        }

        internal override object Create(int width, int height, string label)
        {
            var size = append.GetParameters()[0].ParameterType;
            var kind = size.Assembly.GetType("UnityEditor.GameViewSizeType", true);
            var preset = Activator.CreateInstance(size, Flags, null,
                new object[] { Enum.Parse(kind, "FixedResolution"), width, height, label }, null);
            if ((int)Get(preset, "width") != width || (int)Get(preset, "height") != height)
                throw new InvalidOperationException("Unity rejected the requested dimensions.");
            return preset;
        }

        internal override void Append(object preset) => append.Invoke(group, new[] { preset });
        internal override void Remove(int index)
        {
            CheckTemporarySize();
            remove.Invoke(group, new object[] { index });
        }
    }
}
#endif
