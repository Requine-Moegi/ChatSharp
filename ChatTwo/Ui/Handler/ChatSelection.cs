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

    // Anchor and focus are (message index in Order, character offset).
    // The ids keep that pair attached to the same lines when the log grows.
    private int AnchorMessage = -1;
    private int AnchorIndex;
    private int CaretMessage = -1;
    private int CaretIndex;
    private Guid? AnchorId;
    private Guid? CaretId;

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
            ResolveIndices();
            if (AnchorMessage < 0 || CaretMessage < 0)
                return AnchorId != CaretId || AnchorIndex != CaretIndex;
            return AnchorMessage != CaretMessage || AnchorIndex != CaretIndex;
        }
    }

    public bool IsDragging => Dragging;

    public void BeginFrame()
    {
        HandleMouse();
        // A press on the empty part of a row never hovers a text item, so the
        // log starts that drag itself. A later press on text records the link.
        if (!Pressed
            && ImGui.IsMouseClicked(ImGuiMouseButton.Left)
            && ImGui.IsWindowHovered()
            && !Handler.PopupOpen)
            Press(null, null);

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

    public void SetDisplayedPrefix(Message message, string prefix)
    {
        Texts[message.Id] = prefix + Body(message);
        if (Building?.Id == message.Id && BuildingCursor == 0)
            BuildingText = Texts[message.Id];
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

    public void Press(Chunk? chunk, Payload? payload)
    {
        Pressed = true;
        Dragging = true;
        Moved = false;
        PressPos = ImGui.GetMousePos();
        PressChunk = chunk;
        PressPayload = payload;

        if (Hit(Previous, ImGui.GetMousePos()) is { } hit)
            SetAnchor(hit);
    }

    public string SelectedText()
    {
        if (!HasSelection)
            return string.Empty;

        var (startAt, startIndex, endAt, endIndex) = Normalized();
        if (startAt < 0 || endAt < 0 || startAt >= Order.Count || endAt >= Order.Count)
            return string.Empty;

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
        AnchorMessage = -1;
        CaretMessage = -1;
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

        AutoScroll(mouse);

        if (Hit(Previous, mouse) is { } hit)
            SetCaret(hit);
    }

    private void AutoScroll(Vector2 mouse)
    {
        var top = ImGui.GetWindowPos().Y;
        var bottom = top + ImGui.GetWindowSize().Y;
        var step = ImGui.GetTextLineHeightWithSpacing();
        if (mouse.Y < top)
            ImGui.SetScrollY(MathF.Max(0f, ImGui.GetScrollY() - step));
        else if (mouse.Y > bottom)
            ImGui.SetScrollY(MathF.Min(ImGui.GetScrollMaxY(), ImGui.GetScrollY() + step));
    }

    private void HandleRelease()
    {
        if (!Pressed || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        Pressed = false;
        Dragging = false;

        if (!Moved)
        {
            // A plain click clears the selection. A link still opens.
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
        if (!HasSelection)
            return;

        var (startAt, startIndex, endAt, endIndex) = Normalized();
        if (!Covers(messageId, start, start + text.Length, startAt, startIndex, endAt, endIndex))
            return;

        var messageAt = IndexOf(messageId);
        var from = 0;
        var to = text.Length;
        if (messageAt == startAt)
            from = Math.Clamp(startIndex - start, 0, text.Length);
        if (messageAt == endAt)
            to = Math.Clamp(endIndex - start, 0, text.Length);
        if (to <= from)
            return;

        var x0 = min.X + ImGui.CalcTextSize(text[..from]).X;
        var x1 = min.X + ImGui.CalcTextSize(text[..to]).X;
        var y1 = min.Y + ImGui.GetTextLineHeight();
        ImGui.GetWindowDrawList().AddRectFilled(new Vector2(x0, min.Y), new Vector2(x1, y1), 0x663D7EA6);
    }

    private bool Covers(Guid messageId, int pieceStart, int pieceEnd, int startAt, int startIndex, int endAt, int endIndex)
    {
        var messageAt = IndexOf(messageId);
        if (messageAt < 0 || startAt < 0 || endAt < 0)
            return false;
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

    private (int StartMessage, int StartIndex, int EndMessage, int EndIndex) Normalized()
    {
        ResolveIndices();
        var startAt = AnchorMessage;
        var endAt = CaretMessage;
        var startIndex = AnchorIndex;
        var endIndex = CaretIndex;
        if (endAt < startAt || (endAt == startAt && endIndex < startIndex))
            return (endAt, endIndex, startAt, startIndex);
        return (startAt, startIndex, endAt, endIndex);
    }

    private void SetAnchor(HitResult hit)
    {
        AnchorId = hit.MessageId;
        AnchorIndex = hit.Index;
        CaretId = hit.MessageId;
        CaretIndex = hit.Index;
        AnchorMessage = IndexOf(hit.MessageId);
        CaretMessage = AnchorMessage;
    }

    private void SetCaret(HitResult hit)
    {
        CaretId = hit.MessageId;
        CaretIndex = hit.Index;
        CaretMessage = IndexOf(hit.MessageId);
    }

    private void ResolveIndices()
    {
        if (AnchorId is { } anchor)
            AnchorMessage = IndexOf(anchor);
        if (CaretId is { } caret)
            CaretMessage = IndexOf(caret);
    }

    private int IndexOf(Guid messageId) => Order.FindIndex(message => message.Id == messageId);

    private static HitResult? Hit(List<Piece> pieces, Vector2 mouse)
    {
        // Test every drawn line. When two rows overlap, the row whose center
        // is closer to the pointer wins, and a tie goes to the later message.
        Piece? band = null;
        var bandScore = float.MaxValue;
        Piece? nearest = null;
        var nearestDistance = float.MaxValue;

        foreach (var piece in pieces)
        {
            // Item rects share an edge with the next line, so the bottom is
            // exclusive. An inclusive bottom assigned that edge to the line below.
            var vertical = mouse.Y < piece.Min.Y ? piece.Min.Y - mouse.Y : mouse.Y >= piece.Max.Y ? mouse.Y - piece.Max.Y : 0f;
            if (vertical < nearestDistance || (vertical == nearestDistance && Later(piece, nearest)))
            {
                nearestDistance = vertical;
                nearest = piece;
            }

            if (mouse.Y < piece.Min.Y || mouse.Y >= piece.Max.Y)
                continue;

            var center = (piece.Min.Y + piece.Max.Y) * 0.5f;
            var score = MathF.Abs(mouse.Y - center);
            if (score < bandScore || (score == bandScore && Later(piece, band)))
            {
                bandScore = score;
                band = piece;
            }
        }

        if (band is { } line)
            return HitOnLine(pieces, line, mouse);

        if (nearest is not { } fallback)
            return null;

        var index = mouse.X <= fallback.Min.X ? 0 : fallback.Text.Length;
        return new HitResult(fallback.MessageId, fallback.Start + index);
    }

    private static HitResult HitOnLine(List<Piece> pieces, Piece line, Vector2 mouse)
    {
        Piece? inside = null;
        Piece? closest = null;
        var closestDistance = float.MaxValue;

        foreach (var piece in pieces)
        {
            // Touching the next line's top edge is not the same row. Require
            // the rects to overlap by most of the line height.
            var overlap = MathF.Min(piece.Max.Y, line.Max.Y) - MathF.Max(piece.Min.Y, line.Min.Y);
            var lineHeight = MathF.Max(1f, line.Max.Y - line.Min.Y);
            if (overlap < lineHeight * 0.5f)
                continue;

            if (mouse.X >= piece.Min.X && mouse.X <= piece.Max.X)
            {
                if (inside == null || Later(piece, inside))
                    inside = piece;
                continue;
            }

            var distance = mouse.X < piece.Min.X ? piece.Min.X - mouse.X : mouse.X - piece.Max.X;
            if (distance < closestDistance || (distance == closestDistance && Later(piece, closest)))
            {
                closestDistance = distance;
                closest = piece;
            }
        }

        var chosen = inside ?? closest ?? line;
        if (mouse.X >= chosen.Min.X && mouse.X <= chosen.Max.X)
            return new HitResult(chosen.MessageId, chosen.Start + IndexAt(chosen.Text, mouse.X - chosen.Min.X));

        var index = mouse.X <= chosen.Min.X ? 0 : chosen.Text.Length;
        return new HitResult(chosen.MessageId, chosen.Start + index);
    }

    private static bool Later(Piece piece, Piece? other) =>
        other is not { } previous || piece.Min.Y > previous.Min.Y || (piece.Min.Y == previous.Min.Y && piece.Min.X >= previous.Min.X);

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
