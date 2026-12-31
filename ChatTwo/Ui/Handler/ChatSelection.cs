using System.Numerics;
using System.Text;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.ImGuiNotification;

namespace ChatTwo.Ui.Handler;

/// <summary>
/// Left-drag text selection for one chat log. Pieces are recorded while the log
/// draws, then hit-tested on the next frame so a click can start a selection
/// against text that was already laid out.
/// </summary>
public sealed class ChatSelection
{
    private readonly PayloadHandler Handler;

    private readonly List<Message> Order = [];
    private readonly Dictionary<Guid, string> Texts = [];
    private readonly List<Piece> Previous = [];
    private readonly List<Piece> Current = [];

    private Message? Building;
    private string BuildingText = "";
    private int BuildingCursor;

    private bool Pressed;
    private bool Dragging;
    private bool Moved;
    private Vector2 PressPos;
    private Chunk? PressChunk;
    private Payload? PressPayload;

    private Guid? AnchorId;
    private int AnchorIndex;
    private Guid? CaretId;
    private int CaretIndex;

    public ChatSelection(PayloadHandler handler)
    {
        Handler = handler;
    }

    public bool HasSelection
    {
        get
        {
            if (AnchorId == null || CaretId == null)
                return false;
            return AnchorId != CaretId || AnchorIndex != CaretIndex;
        }
    }

    public void BeginFrame()
    {
        HandleMouse();
        Previous.Clear();
        Previous.AddRange(Current);
        Current.Clear();
        Order.Clear();
        Building = null;
    }

    public void Remember(Message message, string prefix)
    {
        Order.Add(message);
        Texts[message.Id] = prefix + Body(message);
    }

    public void BeginMessage(Message message)
    {
        Building = message;
        BuildingText = Texts.GetValueOrDefault(message.Id) ?? Body(message);
        BuildingCursor = 0;
    }

    public void NoteDrawnText(string text)
    {
        if (Building == null || string.IsNullOrEmpty(text))
            return;

        var start = BuildingText.IndexOf(text, BuildingCursor, StringComparison.Ordinal);
        if (start < 0)
            start = BuildingCursor;

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        Current.Add(new Piece(Building.Id, start, text, min, max));
        BuildingCursor = start + text.Length;
        DrawHighlight(Building.Id, start, text, min);
    }

    public void EndFrame()
    {
        // A click that lands after the last piece still needs a release check.
        HandleRelease();
        HandleCopyShortcut();

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)
            && !ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByPopup)
            && !Handler.PopupOpen)
            Clear();
    }

    public void Press(Chunk chunk, Payload? payload)
    {
        Pressed = true;
        Dragging = true;
        Moved = false;
        PressPos = ImGui.GetMousePos();
        PressChunk = chunk;
        PressPayload = payload;

        if (Hit(Previous, ImGui.GetMousePos()) is { } hit)
        {
            AnchorId = hit.MessageId;
            AnchorIndex = hit.Index;
            CaretId = hit.MessageId;
            CaretIndex = hit.Index;
        }
    }

    public string SelectedText()
    {
        if (!HasSelection || AnchorId == null || CaretId == null)
            return string.Empty;

        var (startId, startIndex, endId, endIndex) = Normalized();
        var startAt = Order.FindIndex(message => message.Id == startId);
        var endAt = Order.FindIndex(message => message.Id == endId);
        if (startAt < 0 || endAt < 0)
            return string.Empty;

        if (startAt > endAt)
            (startAt, endAt) = (endAt, startAt);

        var builder = new StringBuilder();
        for (var i = startAt; i <= endAt; i++)
        {
            var message = Order[i];
            var text = Texts.GetValueOrDefault(message.Id) ?? Body(message);
            var from = i == startAt ? Math.Clamp(startIndex, 0, text.Length) : 0;
            var to = i == endAt ? Math.Clamp(endIndex, 0, text.Length) : text.Length;
            if (to < from)
                (from, to) = (to, from);

            if (builder.Length > 0)
                builder.Append('\n');
            builder.Append(text, from, to - from);
        }

        return builder.ToString();
    }

    public void CopySelection()
    {
        var text = SelectedText();
        if (text.Length == 0)
            return;

        ImGui.SetClipboardText(text);
        WrapperUtil.AddNotification(Language.Context_CopySuccess, NotificationType.Info);
    }

    public void Clear()
    {
        AnchorId = null;
        CaretId = null;
        AnchorIndex = 0;
        CaretIndex = 0;
    }

    private void HandleMouse()
    {
        if (!Dragging || !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            return;

        var mouse = ImGui.GetMousePos();
        if (Vector2.Distance(mouse, PressPos) > 3f)
            Moved = true;

        if (Hit(Previous, mouse) is { } hit)
        {
            CaretId = hit.MessageId;
            CaretIndex = hit.Index;
        }
    }

    private void HandleRelease()
    {
        if (!Pressed || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        Pressed = false;
        Dragging = false;

        if (!Moved)
        {
            Clear();
            if (PressChunk != null && PressPayload != null && IsActivatable(PressPayload))
                Handler.ActivateLeftClick(PressChunk, PressPayload);
        }

        PressChunk = null;
        PressPayload = null;
    }

    private void HandleCopyShortcut()
    {
        if (!HasSelection || ImGui.GetIO().WantTextInput)
            return;

        if (ImGui.GetIO().KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.C))
            CopySelection();
    }

    private void DrawHighlight(Guid messageId, int start, string text, Vector2 min)
    {
        if (!HasSelection || AnchorId == null || CaretId == null)
            return;

        var (startId, startIndex, endId, endIndex) = Normalized();
        if (!Covers(messageId, start, start + text.Length, startId, startIndex, endId, endIndex))
            return;

        var from = 0;
        var to = text.Length;
        if (messageId == startId)
            from = Math.Clamp(startIndex - start, 0, text.Length);
        if (messageId == endId)
            to = Math.Clamp(endIndex - start, 0, text.Length);
        if (to <= from)
            return;

        var x0 = min.X + ImGui.CalcTextSize(text[..from]).X;
        var x1 = min.X + ImGui.CalcTextSize(text[..to]).X;
        var y1 = min.Y + ImGui.GetTextLineHeight();
        ImGui.GetWindowDrawList().AddRectFilled(new Vector2(x0, min.Y), new Vector2(x1, y1), 0x663D7EA6);
    }

    private bool Covers(Guid messageId, int pieceStart, int pieceEnd, Guid startId, int startIndex, Guid endId, int endIndex)
    {
        var messageAt = Order.FindIndex(message => message.Id == messageId);
        var startAt = Order.FindIndex(message => message.Id == startId);
        var endAt = Order.FindIndex(message => message.Id == endId);
        if (messageAt < 0 || startAt < 0 || endAt < 0)
            return false;
        if (startAt > endAt)
            (startAt, endAt) = (endAt, startAt);
        if (messageAt < startAt || messageAt > endAt)
            return false;
        if (messageAt > startAt && messageAt < endAt)
            return true;

        var from = messageAt == startAt ? startIndex : 0;
        var to = messageAt == endAt ? endIndex : int.MaxValue;
        if (from > to)
            (from, to) = (to, from);
        return pieceEnd > from && pieceStart < to;
    }

    private (Guid StartId, int StartIndex, Guid EndId, int EndIndex) Normalized()
    {
        var startId = AnchorId!.Value;
        var endId = CaretId!.Value;
        var startIndex = AnchorIndex;
        var endIndex = CaretIndex;
        var startAt = Order.FindIndex(message => message.Id == startId);
        var endAt = Order.FindIndex(message => message.Id == endId);
        if (endAt < startAt || (endAt == startAt && endIndex < startIndex))
            return (endId, endIndex, startId, startIndex);
        return (startId, startIndex, endId, endIndex);
    }

    private static HitResult? Hit(List<Piece> pieces, Vector2 mouse)
    {
        Piece? best = null;
        var bestDistance = float.MaxValue;
        foreach (var piece in pieces)
        {
            if (mouse.Y < piece.Min.Y - 2f || mouse.Y > piece.Max.Y + 2f)
                continue;
            if (mouse.X >= piece.Min.X && mouse.X <= piece.Max.X)
                return new HitResult(piece.MessageId, piece.Start + IndexAt(piece.Text, mouse.X - piece.Min.X));

            var distance = mouse.X < piece.Min.X ? piece.Min.X - mouse.X : mouse.X - piece.Max.X;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = piece;
            }
        }

        if (best == null)
        {
            // Above the first line or below the last: snap to the nearest piece vertically.
            foreach (var piece in pieces)
            {
                var distance = mouse.Y < piece.Min.Y ? piece.Min.Y - mouse.Y : mouse.Y - piece.Max.Y;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = piece;
                }
            }
        }

        if (best is not { } nearest)
            return null;

        var index = mouse.X <= nearest.Min.X ? 0 : nearest.Text.Length;
        return new HitResult(nearest.MessageId, nearest.Start + index);
    }

    private static int IndexAt(string text, float x)
    {
        if (x <= 0f || text.Length == 0)
            return 0;

        var width = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var next = width + ImGui.CalcTextSize(text[i].ToString()).X;
            if (x < (width + next) * 0.5f)
                return i;
            width = next;
        }

        return text.Length;
    }

    private static bool IsActivatable(Payload payload) => payload is MapLinkPayload or QuestPayload or DalamudLinkPayload or Dalamud.Game.Text.SeStringHandling.Payloads.PartyFinderPayload or AchievementPayload or UriPayload or RawPayload or ChatTwo.Util.PartyFinderPayload;

    private static string Body(Message message)
    {
        var builder = new StringBuilder();
        foreach (var chunk in message.Sender.Concat(message.Content))
        {
            if (chunk is TextChunk text)
                builder.Append(text.Content);
        }

        return builder.ToString();
    }

    private readonly record struct Piece(Guid MessageId, int Start, string Text, Vector2 Min, Vector2 Max);

    private readonly record struct HitResult(Guid MessageId, int Index);
}
