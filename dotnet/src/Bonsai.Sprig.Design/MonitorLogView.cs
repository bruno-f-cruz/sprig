using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;
using Hexa.NET.ImGui;
using Sprig;

namespace Bonsai.Sprig.Design
{
    using ImGui = Hexa.NET.ImGui.ImGui;

    /// <summary>
    /// Draws a <see cref="MonitorLog"/>: a toolbar (search, kind and name filters, Live/Paused, Clear, Follow), a
    /// table of messages, and the JSON of the selected message. Colors come from the current ImGui style.
    /// </summary>
    /// <remarks>Call <see cref="Draw"/> on the UI thread, once per frame.</remarks>
    public sealed class MonitorLogView
    {
        const int MaxFilterLength = 256;
        const int MaxCellLength = 300;
        static readonly MessageKind[] Kinds = (MessageKind[])Enum.GetValues(typeof(MessageKind));
        static int lastScopeId;

        readonly MonitorLog log;
        readonly int scopeId = Interlocked.Increment(ref lastScopeId);
        IReadOnlyList<MonitorLog.Row> rows = new MonitorLog.Row[0];
        MonitorLog.Row selected;
        string filterText = "";
        bool follow = true;

        public MonitorLogView(MonitorLog log)
        {
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public MonitorLog.Row Selected => selected;

        internal void Select(MonitorLog.Row row) => selected = row;

        public void Draw()
        {
            // Own ID scope: several monitors can share one window.
            ImGui.PushID(scopeId);
            try { DrawView(); }
            finally { ImGui.PopID(); }
        }

        void DrawView()
        {
            rows = log.Visible();
            DrawToolbar();
            var em = ImGui.GetFontSize();
            var available = ImGui.GetContentRegionAvail();
            var detailHeight = selected != null ? Math.Max(6 * em, available.Y * 0.35f) : 0f;
            var spacing = selected != null ? ImGui.GetStyle().ItemSpacing.Y : 0f;
            DrawTable(new Vector2(0, Math.Max(4 * em, available.Y - detailHeight - spacing)));
            if (selected != null) DrawDetail();
        }

        void DrawToolbar()
        {
            var em = ImGui.GetFontSize();
            ImGui.SetNextItemWidth(14 * em);
            if (ImGui.InputTextWithHint("##Search", "Search name or JSON", ref filterText, new UIntPtr(MaxFilterLength)))
            {
                log.TextFilter = filterText;
            }

            ImGui.SameLine();
            var hiddenKinds = log.HiddenKinds.Count;
            if (ImGui.Button(hiddenKinds > 0 ? $"Kinds ({hiddenKinds} hidden)###Kinds" : "Kinds###Kinds")) ImGui.OpenPopup("##KindsPopup");
            DrawKindsPopup();

            ImGui.SameLine();
            var hiddenNames = log.HiddenNames.Count;
            if (ImGui.Button(hiddenNames > 0 ? $"Names ({hiddenNames} hidden)###Names" : "Names###Names")) ImGui.OpenPopup("##NamesPopup");
            DrawNamesPopup();

            ImGui.SameLine();
            if (ImGui.Button(log.Paused ? "Paused###Pause" : "Live###Pause")) log.Paused = !log.Paused;
            Tooltip("Freeze the table. Messages are still recorded.");

            ImGui.SameLine();
            if (ImGui.Button("Clear"))
            {
                log.Clear();
                rows = new MonitorLog.Row[0];
                selected = null;
            }

            ImGui.SameLine();
            ImGui.Checkbox("Follow", ref follow);
            Tooltip("Scroll to the newest message.");

            ImGui.SameLine();
            ImGui.TextDisabled($"{rows.Count} shown / {log.TotalCount} received");
        }

        void DrawKindsPopup()
        {
            if (!ImGui.BeginPopup("##KindsPopup")) return;
            foreach (var kind in Kinds)
            {
                var shown = !log.HiddenKinds.Contains(kind);
                if (ImGui.Checkbox(kind.ToString(), ref shown))
                {
                    if (shown) log.HiddenKinds.Remove(kind);
                    else log.HiddenKinds.Add(kind);
                }
            }
            ImGui.EndPopup();
        }

        void DrawNamesPopup()
        {
            if (!ImGui.BeginPopup("##NamesPopup")) return;
            var names = log.Names();
            if (ImGui.SmallButton("All")) log.HiddenNames.Clear();
            ImGui.SameLine();
            if (ImGui.SmallButton("None"))
            {
                foreach (var name in names) log.HiddenNames.Add(name);
            }
            ImGui.Separator();
            if (names.Count == 0) ImGui.TextDisabled("No messages yet.");
            foreach (var name in names)
            {
                var shown = !log.HiddenNames.Contains(name);
                if (ImGui.Checkbox((name.Length > 0 ? name : "(no name)") + "##" + name, ref shown))
                {
                    if (shown) log.HiddenNames.Remove(name);
                    else log.HiddenNames.Add(name);
                }
            }
            ImGui.EndPopup();
        }

        unsafe void DrawTable(Vector2 size)
        {
            const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV |
                ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX | ImGuiTableFlags.Resizable |
                ImGuiTableFlags.SizingFixedFit;
            if (!ImGui.BeginTable("##Messages", 7, flags, size)) return;

            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, Width("00:00:00.000"));
            ImGui.TableSetupColumn("Dir", ImGuiTableColumnFlags.WidthFixed, Width("out"));
            ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, Width("notification"));
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, Width("SomeOperationName"));
            ImGui.TableSetupColumn("Id / Seq", ImGuiTableColumnFlags.WidthFixed, Width("00000000-0000"));
            ImGui.TableSetupColumn("Latency", ImGuiTableColumnFlags.WidthFixed, Width("00000.0 ms"));
            ImGui.TableSetupColumn("Payload", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            var clipper = ImGui.ImGuiListClipper();
            ImGui.Begin(clipper, rows.Count);
            while (ImGui.Step(clipper))
            {
                for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++) DrawRow(rows[i]);
            }
            ImGui.End(clipper);
            ImGui.Destroy(clipper);

            if (follow && !log.Paused && ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - ImGui.GetTextLineHeightWithSpacing() * 2)
            {
                ImGui.SetScrollHereY(1f);
            }
            ImGui.EndTable();
        }

        void DrawRow(MonitorLog.Row row)
        {
            var entry = row.Entry;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.PushID(row.Number.ToString(CultureInfo.InvariantCulture));
            if (ImGui.Selectable(entry.ArrivedAt.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                                 ReferenceEquals(row, selected), ImGuiSelectableFlags.SpanAllColumns))
            {
                selected = ReferenceEquals(row, selected) ? null : row;
            }
            ImGui.PopID();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Direction == MessageDirection.In ? "in" : "out");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(KindText(entry.Kind));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Id ?? (entry.Seq.HasValue ? entry.Seq.Value.ToString(CultureInfo.InvariantCulture) : ""));
            ImGui.TableNextColumn();
            var latency = log.Latency(row);
            if (latency.HasValue) ImGui.TextUnformatted(FormatLatency(latency.Value));
            ImGui.TableNextColumn();
            DrawPayload(row.Payload);
        }

        static void DrawPayload(string payload)
        {
            if (payload.Length == 0) return;
            var width = ImGui.GetContentRegionAvail().X;
            ImGui.TextUnformatted(payload.Length > MaxCellLength ? payload.Substring(0, MaxCellLength) + "..." : payload);
            var clipped = payload.Length > MaxCellLength || ImGui.CalcTextSize(payload).X > width;
            if (clipped && ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()))
            {
                ImGui.BeginTooltip();
                ImGui.PushTextWrapPos(ImGui.GetFontSize() * 40);
                ImGui.TextUnformatted(payload);
                ImGui.PopTextWrapPos();
                ImGui.EndTooltip();
            }
        }

        void DrawDetail()
        {
            var row = selected;
            var entry = row.Entry;
            ImGui.BeginChild("##Detail", Vector2.Zero, ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
            ImGui.TextUnformatted($"{(entry.Direction == MessageDirection.In ? "in" : "out")} {KindText(entry.Kind)} {entry.Name}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Copy")) ImGui.SetClipboardText(row.Detail);
            Tooltip("Copy the message as JSON.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Close")) selected = null;
            var latency = log.Latency(row);
            ImGui.TextDisabled(entry.ArrivedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + (latency.HasValue ? "   latency " + FormatLatency(latency.Value) : ""));
            ImGui.Separator();
            ImGui.TextUnformatted(row.Detail);
            ImGui.EndChild();
        }

        static float Width(string sample) => ImGui.CalcTextSize(sample).X + ImGui.GetStyle().CellPadding.X * 2;

        static string KindText(MessageKind kind) => kind.ToString().ToLowerInvariant();

        static string FormatLatency(TimeSpan latency) =>
            latency.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms";

        static void Tooltip(string text)
        {
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
        }
    }
}
