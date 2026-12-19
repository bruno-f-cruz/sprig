using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;

namespace Bonsai.Sprig.Design.Tests
{
    using ImGui = Hexa.NET.ImGui.ImGui;

    /// <summary>
    /// An ImGui context with no window or GPU, for running frames in tests.
    /// </summary>
    /// <remarks>
    /// Recoverable ImGui errors (unbalanced Begin/End, Push/Pop, ...) are collected in
    /// <see cref="Errors"/> instead of asserting. Copied from AllenNeuralDynamics.Core.Design.Tests,
    /// without ImPlot and the AIND style.
    /// </remarks>
    sealed unsafe class HeadlessImGui : IDisposable
    {
        readonly ImGuiContextPtr context;
        readonly ErrorCallback errorCallback;
        readonly List<string> errors = new List<string>();

        public HeadlessImGui(float width = 800, float height = 600)
        {
            context = ImGui.CreateContext();
            ImGui.SetCurrentContext(context);

            errorCallback = (ctx, userData, message) => errors.Add(Marshal.PtrToStringAnsi((IntPtr)message));
            context.ErrorCallback = Marshal.GetFunctionPointerForDelegate(errorCallback).ToPointer();

            var io = ImGui.GetIO();
            io.DisplaySize = new Vector2(width, height);
            io.DeltaTime = 1f / 60f;
            io.IniFilename = null;
            io.ConfigErrorRecoveryEnableAssert = false;
            io.ConfigErrorRecoveryEnableTooltip = false;
            // Like the OpenGL backend: the font atlas may grow during a frame.
            io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures;
        }

        /// <summary>Gets the recoverable errors raised so far.</summary>
        public IReadOnlyList<string> Errors => errors;

        /// <summary>Runs one frame, calling <paramref name="draw"/> inside a window filling the display.</summary>
        public void Frame(Action draw)
        {
            ImGui.SetCurrentContext(context);
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(ImGui.GetIO().DisplaySize);
            ImGui.Begin("Test", ImGuiWindowFlags.NoDecoration);
            draw();
            ImGui.End();
            ImGui.Render();
        }

        /// <summary>Runs <paramref name="count"/> frames.</summary>
        public void Frames(int count, Action draw)
        {
            for (int i = 0; i < count; i++) Frame(draw);
        }

        /// <summary>
        /// Hovers the mouse over a grid of points and returns the points where ImGui saw two or
        /// more items with the hovered ID (the "conflicting ID" programmer error, which ImGui only
        /// detects under the mouse). Empty when every hovered item has a unique ID.
        /// </summary>
        public IReadOnlyList<Vector2> FindIdConflicts(Action draw, float step = 12f)
        {
            var io = ImGui.GetIO();
            io.ConfigDebugHighlightIdConflicts = true;
            var conflicts = new List<Vector2>();
            Frames(2, draw); // lay out once before hovering
            for (var y = step / 2; y < io.DisplaySize.Y; y += step)
            {
                for (var x = step / 2; x < io.DisplaySize.X; x += step)
                {
                    io.AddMousePosEvent(x, y);
                    // The hovered ID settles one frame after the mouse moves; the count is from the frame before.
                    Frames(2, draw);
                    if (context.HoveredIdPreviousFrameItemCount > 1) conflicts.Add(new Vector2(x, y));
                }
            }
            io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
            Frame(draw);
            return conflicts;
        }

        public void Dispose()
        {
            ImGui.SetCurrentContext(null);
            ImGui.DestroyContext(context);
            GC.KeepAlive(errorCallback);
        }
    }
}
