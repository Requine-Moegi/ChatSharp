using System.Runtime.InteropServices;
using System.Text;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.ImGuiNotification;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace ChatTwo.GameFunctions;

/// <summary>
/// Opens the game's own Report RMT confirmation for a chat line.
/// The log index comes from RaptureLogModule. The native chat link handler is
/// then given either the rendered panel link or a link built from that log entry.
/// </summary>
public static unsafe class Report
{
    private const int AddonReport = 10870;
    private const int AddonReportRmt = 10874;
    private const int MaxLinkNodes = 4096;
    private const int TimeoutFrames = 120;
    private const int PanelWaitFrames = 8;

    private enum Step
    {
        Idle,
        WaitForPanel,
        OpenMenu,
        ChooseReport,
        ChooseRmt,
        WaitForConfirm,
    }

    private static Step Current;
    private static int FramesLeft;
    private static int PanelWaitLeft;
    private static string PlayerName = string.Empty;
    private static ulong ContentId;
    private static ushort WorldId;
    private static int LogIndex = -1;
    private static string LogLine = string.Empty;
    private static bool ClickIssued;
    private static bool SyntheticTried;
    private static GCHandle PayloadPin;
    private static nint LinkMemory;

    /// <summary>
    /// True while the report flow needs the native chat panels to stay visible
    /// long enough to rebuild their link lists.
    /// </summary>
    public static bool HoldNativeChat => Current is Step.WaitForPanel or Step.OpenMenu;

    public static bool TryBegin(Message message, string playerName, ushort worldId)
    {
        Cancel(false);

        PlayerName = playerName ?? string.Empty;
        ContentId = message.ContentId;
        WorldId = worldId;
        Log("[Report] TryBegin name={Name} world={World} contentId={ContentId} storedIndex={Stored} date={Date}",
            PlayerName, WorldId, ContentId, message.LogMessageIndex?.ToString() ?? "none", message.Date);

        if (string.IsNullOrWhiteSpace(PlayerName))
            return Fail("TryBegin", "player name is empty");

        if (LogViewer.MemberFunctionPointers.HandleLinkClick == null)
        {
            Warn("[Report] TryBegin HandleLinkClick signature was not found");
            HideShownPanels();
            Cancel(false);
            WrapperUtil.AddNotification(Language.Context_ReportUnavailable, NotificationType.Warning);
            return false;
        }

        if (!TryResolveLogIndex(message, PlayerName, out var logIndex, out var logLine))
            return Fail("TryResolveLogIndex", "no unique RaptureLogModule entry matched this message");

        LogIndex = logIndex;
        LogLine = logLine;
        Current = Step.OpenMenu;
        FramesLeft = TimeoutFrames;
        Log("[Report] TryBegin resolved index={Index} line={Line}", LogIndex, Trim(LogLine));

        Update();
        return Current != Step.Idle || ConfirmVisible();
    }

    public static void Update()
    {
        if (Current == Step.Idle)
            return;

        try
        {
            if (--FramesLeft < 0)
            {
                Timeout();
                return;
            }

            switch (Current)
            {
                case Step.WaitForPanel:
                    WaitForPanel();
                    break;
                case Step.OpenMenu:
                    OpenNativeMenu();
                    break;
                case Step.ChooseReport:
                    ChooseReport();
                    break;
                case Step.ChooseRmt:
                    ChooseRmt();
                    break;
                case Step.WaitForConfirm:
                    WaitForConfirm();
                    break;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[Report] Update step={Step} name={Name} world={World} contentId={ContentId} index={Index}",
                Current, PlayerName, WorldId, ContentId, LogIndex);
            Fail("Update", "exception while opening the game report flow");
        }
    }

    private static void WaitForPanel()
    {
        ShowNativePanels();
        if (--PanelWaitLeft > 0)
            return;

        Current = Step.OpenMenu;
        OpenNativeMenu();
    }

    private static void OpenNativeMenu()
    {
        if (ClickIssued)
        {
            if (!MenuVisible() && !ConfirmVisible())
                return;
        }
        else if (!TryClickLink())
        {
            return;
        }

        Log("[Report] OpenNativeMenu menuVisible={Menu} confirmVisible={Confirm} target={Target} targetContentId={TargetId}",
            MenuVisible(), ConfirmVisible(), TargetName(), TargetContentId());

        if (!MenuVisible() && !ConfirmVisible())
            return;

        if (!MenuTargetsPlayer())
        {
            CloseNativeMenus();
            Fail("MenuTargetsPlayer", "native menu target did not match the clicked player");
            return;
        }

        HideShownPanels();
        Current = Step.ChooseReport;
        ChooseReport();
    }

    private static bool TryClickLink()
    {
        if (TryFindPlayerLink(out var panel, out var link, out var panelIndex))
        {
            Log("[Report] OpenNativeMenu using panel link panel={Panel} linkIndex={LinkIndex} logIndex={LogIndex}",
                panelIndex, link->LinkIndex, LogIndex);
            ClickLink(panel, link);
            return ClickIssued;
        }

        if (!SyntheticTried && PanelWaitLeft <= 0 && Current != Step.WaitForPanel)
        {
            // Give the hidden panels a few frames with visibility restored before giving up on their link lists.
            PanelWaitLeft = PanelWaitFrames;
            Current = Step.WaitForPanel;
            ShowNativePanels();
            Log("[Report] TryFindPlayerLink no panel link yet; showing ChatLogPanel_0..3 for {Frames} frames", PanelWaitFrames);
            return false;
        }

        if (!SyntheticTried && TryBuildLogLink(out var synthetic))
        {
            SyntheticTried = true;
            var clickPanel = GetPanel(0);
            if (clickPanel == null)
                clickPanel = GetPanel(1);
            if (clickPanel == null)
                clickPanel = GetPanel(2);
            if (clickPanel == null)
                clickPanel = GetPanel(3);
            if (clickPanel == null)
            {
                Fail("OpenNativeMenu", "no ChatLogPanel addon is ready for HandleLinkClick");
                return false;
            }

            Log("[Report] OpenNativeMenu using log-entry link linkIndex={LinkIndex} logIndex={LogIndex}", synthetic->LinkIndex, LogIndex);
            ClickLink(clickPanel, synthetic);
            return ClickIssued;
        }

        Fail("TryFindPlayerLink", "no player link on the chat panels and no link could be built from the log entry");
        return false;
    }

    private static void ClickLink(AddonChatLogPanel* panel, LinkData* link)
    {
        var viewer = &panel->LogViewer;
        viewer->HandleLinkClick(link);
        ClickIssued = true;
        Log("[Report] HandleLinkClick issued menuVisible={Menu} confirmVisible={Confirm}", MenuVisible(), ConfirmVisible());
    }

    private static void ChooseReport()
    {
        if (ConfirmVisible())
        {
            Log("[Report] ChooseReport confirmation already visible");
            Finish();
            return;
        }

        if (!MenuVisible())
        {
            Log("[Report] ChooseReport waiting; ContextMenu is not visible");
            return;
        }

        LogMenuLabels("ChooseReport");
        if (TrySelectLabel(AddonText(AddonReportRmt), "Report RMT Activity"))
        {
            Current = Step.WaitForConfirm;
            return;
        }

        if (!TrySelectLabel(AddonText(AddonReport), "Report"))
        {
            Log("[Report] ChooseReport labels did not include Report or Report RMT Activity");
            return;
        }

        Current = Step.ChooseRmt;
    }

    private static void ChooseRmt()
    {
        if (ConfirmVisible())
        {
            Log("[Report] ChooseRmt confirmation already visible");
            Finish();
            return;
        }

        if (!SubmenuVisible() && !MenuVisible())
        {
            Log("[Report] ChooseRmt waiting; neither ContextMenu nor AddonContextSub is visible");
            return;
        }

        LogMenuLabels("ChooseRmt");
        if (!TrySelectLabel(AddonText(AddonReportRmt), "Report RMT Activity"))
        {
            Log("[Report] ChooseRmt submenu did not include Report RMT Activity");
            return;
        }

        Current = Step.WaitForConfirm;
    }

    private static void WaitForConfirm()
    {
        if (!ConfirmVisible())
            return;

        Log("[Report] WaitForConfirm game confirmation is visible");
        Finish();
    }

    private static void Finish()
    {
        CloseNativeMenus();
        HideShownPanels();
        Cancel(false);
    }

    private static void Timeout()
    {
        Warn("[Report] Timeout step={Step} name={Name} world={World} contentId={ContentId} index={Index} menu={Menu} submenu={Sub} confirm={Confirm} clickIssued={Click}",
            Current, PlayerName, WorldId, ContentId, LogIndex, MenuVisible(), SubmenuVisible(), ConfirmVisible(), ClickIssued);
        LogMenuLabels("Timeout");

        if (ConfirmVisible())
        {
            Finish();
            return;
        }

        if (MenuVisible() || SubmenuVisible())
        {
            HideShownPanels();
            WrapperUtil.AddNotification(Language.Context_ReportMenuOpen, NotificationType.Info);
            Cancel(false);
            return;
        }

        Fail("Timeout", "native report menu and confirmation never appeared");
    }

    private static bool TryResolveLogIndex(Message message, string playerName, out int logIndex, out string logLine)
    {
        logIndex = -1;
        logLine = string.Empty;

        var module = RaptureLogModule.Instance();
        if (module == null)
        {
            Warn("[Report] TryResolveLogIndex RaptureLogModule is null");
            return false;
        }

        var count = (int)module->GetLogMessageCount();
        var current = (int)module->GetCurrentLogIndex();
        Log("[Report] TryResolveLogIndex count={Count} current={Current} stored={Stored} contentId={ContentId} name={Name}",
            count, current, message.LogMessageIndex?.ToString() ?? "none", message.ContentId, playerName);

        if (message.LogMessageIndex is int stored)
        {
            if (StoredEntryMatches(module, stored, message, playerName, out var reason))
            {
                logIndex = stored;
                logLine = ReadLogLine(module, stored);
                Log("[Report] TryResolveLogIndex accepted stored index {Index}", stored);
                return true;
            }

            Log("[Report] TryResolveLogIndex rejected stored index {Index}: {Reason}", stored, reason);
        }

        var candidates = new List<(int Index, int Score, int Timestamp)>();
        var seen = new HashSet<int>();

        void Consider(int index, string source)
        {
            if (!seen.Add(index))
                return;

            if (!EntryMatches(module, index, message, playerName, out var reason, out var score, out var timestamp))
            {
                if (reason.StartsWith("sender", StringComparison.Ordinal) || reason.StartsWith("content", StringComparison.Ordinal) || reason.StartsWith("text", StringComparison.Ordinal))
                    Log("[Report] TryResolveLogIndex reject index={Index} via {Source}: {Reason}", index, source, reason);
                return;
            }

            candidates.Add((index, score, timestamp));
            Log("[Report] TryResolveLogIndex candidate index={Index} via {Source} score={Score} timestamp={Timestamp}", index, source, score, timestamp);
        }

        if (module->MsgSourceArray != null)
        {
            for (var i = 0; i < module->MsgSourceArrayLength; i++)
            {
                var entry = module->MsgSourceArray[i];
                if (message.ContentId != 0 && entry.ContentId != message.ContentId)
                    continue;
                Consider(entry.LogMessageIndex, "MsgSourceArray");
            }
        }

        if (count > 0)
        {
            for (var offset = 0; offset <= count + 1; offset++)
            {
                var index = current - offset;
                if (index < 0)
                    break;
                Consider(index, "log");
            }

            // Some sessions keep absolute indices well above the live count.
            if (current > count + 1)
            {
                for (var index = 0; index < count; index++)
                    Consider(index, "log-low");
            }
        }

        if (candidates.Count == 0)
        {
            Warn("[Report] TryResolveLogIndex no candidates for {Name} contentId={ContentId}", playerName, message.ContentId);
            return false;
        }

        var bestScore = candidates.Max(candidate => candidate.Score);
        var best = candidates.Where(candidate => candidate.Score == bestScore).ToList();
        if (best.Count > 1)
        {
            var messageTime = message.Date.ToUnixTimeSeconds();
            best = best
                .OrderBy(candidate => candidate.Timestamp > 1_000_000_000 ? Math.Abs(candidate.Timestamp - messageTime) : long.MaxValue)
                .ThenByDescending(candidate => candidate.Index)
                .ToList();
            Log("[Report] TryResolveLogIndex {Count} candidates tied at score {Score}; keeping closest timestamp then newest index {Index}",
                best.Count, bestScore, best[0].Index);
        }

        logIndex = best[0].Index;
        logLine = ReadLogLine(module, logIndex);
        return true;
    }

    private static bool StoredEntryMatches(RaptureLogModule* module, int index, Message message, string playerName, out string reason)
    {
        if (!module->GetLogMessageDetail(index, out var sender, out var body, out _, out _, out _, out _))
        {
            reason = "GetLogMessageDetail failed";
            return false;
        }

        var senderText = Normalize(Plain(sender));
        if (!senderText.Contains(Normalize(playerName), StringComparison.OrdinalIgnoreCase))
        {
            reason = $"sender '{Trim(senderText)}' does not contain '{playerName}'";
            return false;
        }

        if (message.ContentId != 0 && TrySource(module, index, out var source) && source.ContentId != 0 && source.ContentId != message.ContentId)
        {
            reason = $"content id {source.ContentId} != {message.ContentId}";
            return false;
        }

        if (message.ContentId == 0 && !ContentMatches(message, body))
        {
            reason = $"text '{Trim(Normalize(Plain(body)))}' does not match the clicked message";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static bool EntryMatches(RaptureLogModule* module, int index, Message message, string playerName, out string reason, out int score, out int timestamp)
    {
        score = 0;
        timestamp = 0;
        if (!module->GetLogMessageDetail(index, out var sender, out var body, out _, out _, out _, out timestamp))
        {
            reason = "GetLogMessageDetail failed";
            return false;
        }

        var senderText = Normalize(Plain(sender));
        if (!senderText.Contains(Normalize(playerName), StringComparison.OrdinalIgnoreCase))
        {
            reason = $"sender '{Trim(senderText)}' does not contain '{playerName}'";
            return false;
        }

        var sourceMatched = message.ContentId != 0 && TrySource(module, index, out var source) && source.ContentId == message.ContentId;
        if (message.ContentId != 0 && TrySource(module, index, out source) && source.ContentId != 0 && source.ContentId != message.ContentId)
        {
            reason = $"content id {source.ContentId} != {message.ContentId}";
            return false;
        }

        var textMatched = ContentMatches(message, body);
        if (!sourceMatched && !textMatched)
        {
            reason = $"text '{Trim(Normalize(Plain(body)))}' does not match and content id did not match";
            return false;
        }

        if (sourceMatched)
            score += 4;
        if (textMatched)
            score += 2;
        if (timestamp > 1_000_000_000 && Math.Abs(timestamp - message.Date.ToUnixTimeSeconds()) <= 60)
            score += 1;

        reason = string.Empty;
        return true;
    }

    private static bool ContentMatches(Message message, byte[] body)
    {
        var content = Normalize(message.ContentSource.TextValue);
        var bodyText = Normalize(Plain(body));
        if (content.Length == 0 || bodyText.Length == 0)
            return false;

        return bodyText.Contains(content, StringComparison.OrdinalIgnoreCase) || content.Contains(bodyText, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySource(RaptureLogModule* module, int index, out LogMessageSource source)
    {
        source = default;
        if (module->MsgSourceArray == null)
            return false;

        for (var i = 0; i < module->MsgSourceArrayLength; i++)
        {
            var entry = module->MsgSourceArray[i];
            if (entry.LogMessageIndex != index)
                continue;

            source = entry;
            return true;
        }

        return false;
    }

    private static string ReadLogLine(RaptureLogModule* module, int index)
    {
        if (!module->GetLogMessage(index, out var raw))
            return string.Empty;
        return Plain(raw);
    }

    private static bool TryFindPlayerLink(out AddonChatLogPanel* panel, out LinkData* link, out int panelIndex)
    {
        panel = null;
        link = null;
        panelIndex = -1;
        var bestScore = int.MinValue;
        var ties = 0;

        for (var i = 0; i < 4; i++)
        {
            var candidate = GetPanel(i);
            if (candidate == null)
            {
                Log("[Report] TryFindPlayerLink panel {Panel} is not ready", i);
                continue;
            }

            if (candidate->ChatText == null || candidate->ChatText->LinkData == null)
            {
                Log("[Report] TryFindPlayerLink panel {Panel} visible={Visible} has no link list", i, candidate->IsVisible);
                continue;
            }

            var text = candidate->ChatText;
            var node = text->LinkData->First.Value;
            var links = 0;
            var playerLinks = 0;
            var guard = 0;
            while (node != null && guard++ < MaxLinkNodes)
            {
                var data = node->Value.Value;
                node = node->Next;
                links++;
                if (data == null || data->LinkType != 0)
                    continue;

                playerLinks++;
                var nameHit = PayloadContains(data, PlayerName);
                var worldHit = WorldMatches(data);
                Log("[Report] TryFindPlayerLink panel={Panel} linkIndex={LinkIndex} values={V1},{V2},{V3} nameHit={NameHit} worldHit={WorldHit}",
                    i, data->LinkIndex, data->UIntValue1, data->UIntValue2, data->UIntValue3, nameHit, worldHit);

                if (!nameHit || !worldHit)
                    continue;

                var score = ScoreLink(text, data);
                if (score > bestScore)
                {
                    bestScore = score;
                    panel = candidate;
                    link = data;
                    panelIndex = i;
                    ties = 1;
                }
                else if (score == bestScore)
                {
                    ties++;
                }
            }

            Log("[Report] TryFindPlayerLink panel {Panel} visible={Visible} links={Links} playerLinks={PlayerLinks}",
                i, candidate->IsVisible, links, playerLinks);
        }

        if (link == null)
        {
            Log("[Report] TryFindPlayerLink found no matching player link");
            return false;
        }

        if (ties == 1)
            return true;

        Warn("[Report] TryFindPlayerLink {Ties} links tied at score {Score}", ties, bestScore);
        return false;
    }

    private static int ScoreLink(AtkTextNode* text, LinkData* link)
    {
        var score = 1;
        if (link->LinkIndex == (ushort)LogIndex)
            score += 4;

        var line = LineText(text, link);
        if (line.Length == 0 || LogLine.Length == 0)
            return score;

        var normalizedLine = Normalize(line);
        var normalizedLog = Normalize(LogLine);
        if (normalizedLine.Contains(normalizedLog, StringComparison.OrdinalIgnoreCase) || normalizedLog.Contains(normalizedLine, StringComparison.OrdinalIgnoreCase))
            score += 3;
        else if (normalizedLine.Contains(Normalize(PlayerName), StringComparison.OrdinalIgnoreCase) && SharesContent(normalizedLine, normalizedLog))
            score += 2;

        return score;
    }

    private static bool SharesContent(string line, string logLine)
    {
        var content = logLine.Replace(PlayerName, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        return content.Length >= 4 && line.Contains(content, StringComparison.OrdinalIgnoreCase);
    }

    private static bool WorldMatches(LinkData* link)
    {
        if (WorldId == 0)
            return true;

        if (link->UIntValue1 == WorldId || link->UIntValue2 == WorldId || link->UIntValue3 == WorldId)
            return true;

        return !LooksLikeWorld(link->UIntValue1) && !LooksLikeWorld(link->UIntValue2) && !LooksLikeWorld(link->UIntValue3);
    }

    private static bool LooksLikeWorld(uint value)
    {
        return value != 0 && Sheets.WorldSheet.HasRow(value);
    }

    private static bool TryBuildLogLink(out LinkData* link)
    {
        link = null;
        var module = RaptureLogModule.Instance();
        if (module == null || LogIndex < 0)
            return false;

        if (!module->GetLogMessageDetail(LogIndex, out var sender, out _, out _, out _, out _, out _))
        {
            Warn("[Report] TryBuildLogLink GetLogMessageDetail failed for index {Index}", LogIndex);
            return false;
        }

        byte[] payload;
        try
        {
            var parsed = SeString.Parse(sender);
            var player = parsed.Payloads.OfType<PlayerPayload>().FirstOrDefault(item =>
                item.PlayerName.Equals(PlayerName, StringComparison.OrdinalIgnoreCase));
            if (player == null)
            {
                Warn("[Report] TryBuildLogLink sender for index {Index} has no player payload for {Name}. sender={Sender}",
                    LogIndex, PlayerName, Trim(Plain(sender)));
                return false;
            }

            payload = player.Encode().Concat(RawPayload.LinkTerminator.Encode()).ToArray();
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[Report] TryBuildLogLink could not parse the log sender for index {Index}", LogIndex);
            return false;
        }

        ReleaseLink();
        PayloadPin = GCHandle.Alloc(payload, GCHandleType.Pinned);
        LinkMemory = Marshal.AllocHGlobal(sizeof(LinkData));
        link = (LinkData*)LinkMemory;
        *link = default;
        link->LinkType = 0;
        link->LinkIndex = (ushort)LogIndex;
        link->Payload = (byte*)PayloadPin.AddrOfPinnedObject();
        link->PayloadEnd = (ushort)Math.Min(payload.Length, ushort.MaxValue);
        link->UIntValue1 = WorldId;
        Log("[Report] TryBuildLogLink built player link index={Index} world={World} payloadBytes={Bytes}", LogIndex, WorldId, payload.Length);
        return true;
    }

    private static bool PayloadContains(LinkData* link, string name)
    {
        if (link->Payload == null || string.IsNullOrEmpty(name))
            return false;

        var needle = Encoding.UTF8.GetBytes(name);
        var length = PayloadLength(link);
        if (length < needle.Length)
            return false;

        for (var i = 0; i <= length - needle.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (ToLower(link->Payload[i + j]) != ToLower(needle[j]))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return true;
        }

        return false;
    }

    private static byte ToLower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static int PayloadLength(LinkData* link)
    {
        var length = 0;
        while (length < 512 && link->Payload[length] != 0)
            length++;
        return length;
    }

    private static string LineText(AtkTextNode* text, LinkData* link)
    {
        var start = text->NodeText.StringPtr.Value;
        if (start == null || link->Payload == null)
            return string.Empty;

        var size = (int)text->NodeText.StringLength;
        if (size <= 0 || size > 1_000_000)
            return string.Empty;

        var offset = (int)(link->Payload - start);
        if (offset < 0 || offset >= size)
            return string.Empty;

        var lineStart = offset;
        while (lineStart > 0 && start[lineStart - 1] != (byte)'\n')
            lineStart--;

        var lineEnd = offset;
        while (lineEnd < size && start[lineEnd] != (byte)'\n' && start[lineEnd] != 0)
            lineEnd++;

        var bytes = new byte[lineEnd - lineStart];
        Marshal.Copy((nint)(start + lineStart), bytes, 0, bytes.Length);
        return Plain(bytes);
    }

    private static bool TrySelectLabel(string localized, string fallback)
    {
        var addon = ActiveMenuAddon();
        if (addon == null)
            return false;

        var index = FindLabelIndex(addon, localized, fallback);
        if (index < 0)
            return false;

        Log("[Report] Selecting menu index {Index} for {Label}", index, fallback);
        ((AddonContextMenu*)addon)->OnMenuSelected(index, 0);
        return true;
    }

    private static int FindLabelIndex(AtkUnitBase* addon, string localized, string fallback)
    {
        var list = FindList(addon);
        if (list == null)
        {
            Warn("[Report] menu addon has no list component");
            return -1;
        }

        var count = list->GetItemCount();
        for (var i = 0; i < count; i++)
        {
            var label = list->GetItemLabel(i).ToString();
            if (LabelMatches(label, localized, fallback))
                return i;
        }

        return -1;
    }

    private static void LogMenuLabels(string step)
    {
        var addon = ActiveMenuAddon();
        if (addon == null)
        {
            Log("[Report] {Step} no visible context menu addon", step);
            return;
        }

        var list = FindList(addon);
        if (list == null)
        {
            Log("[Report] {Step} context menu has no list", step);
            return;
        }

        var labels = new List<string>();
        var count = list->GetItemCount();
        for (var i = 0; i < count; i++)
            labels.Add(list->GetItemLabel(i).ToString());

        Log("[Report] {Step} menu labels: {Labels}", step, string.Join(" | ", labels));
    }

    private static bool LabelMatches(string label, string localized, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label))
            return false;

        label = NormalizeLabel(label);
        if (!string.IsNullOrWhiteSpace(localized) && LabelEquals(label, NormalizeLabel(localized)))
            return true;
        return LabelEquals(label, fallback);
    }

    private static bool LabelEquals(string label, string expected)
    {
        if (label.Equals(expected, StringComparison.OrdinalIgnoreCase))
            return true;
        return label.EndsWith(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLabel(string label)
    {
        var chars = label.Where(c => !char.IsControl(c)).ToArray();
        return new string(chars).Trim();
    }

    private static AtkComponentList* FindList(AtkUnitBase* addon)
    {
        var nodes = addon->UldManager.NodeList;
        if (nodes == null)
            return null;

        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = nodes[i];
            if (node == null)
                continue;

            var list = node->GetAsAtkComponentList();
            if (list != null)
                return list;
        }

        return null;
    }

    private static bool MenuTargetsPlayer()
    {
        var agent = AgentContext.Instance();
        if (agent == null)
        {
            Warn("[Report] MenuTargetsPlayer AgentContext is null");
            return false;
        }

        var target = agent->TargetName.ToString();
        Log("[Report] MenuTargetsPlayer target={Target} contentId={ContentId} expected={Name}/{ExpectedId}",
            target, agent->TargetContentId, PlayerName, ContentId);

        if (!string.IsNullOrEmpty(target) && !Normalize(target).Contains(Normalize(PlayerName), StringComparison.OrdinalIgnoreCase))
            return false;

        if (ContentId != 0 && agent->TargetContentId != 0 && agent->TargetContentId != ContentId)
            return false;

        return true;
    }

    private static string TargetName()
    {
        var agent = AgentContext.Instance();
        return agent == null ? string.Empty : agent->TargetName.ToString();
    }

    private static ulong TargetContentId()
    {
        var agent = AgentContext.Instance();
        return agent == null ? 0 : agent->TargetContentId;
    }

    private static void ShowNativePanels()
    {
        for (var i = 0; i < 4; i++)
        {
            var panel = GetPanel(i);
            if (panel != null)
                panel->IsVisible = true;
        }
    }

    private static void HideShownPanels()
    {
        if (!Plugin.Config.HideChat)
            return;

        for (var i = 0; i < 4; i++)
            GameFunctions.SetAddonInteractable($"ChatLogPanel_{i}", false);
    }

    private static AddonChatLogPanel* GetPanel(int index)
    {
        var addon = GetAddon($"ChatLogPanel_{index}");
        return addon == null ? null : (AddonChatLogPanel*)addon;
    }

    private static AtkUnitBase* ActiveMenuAddon()
    {
        var submenu = GetAddon("AddonContextSub");
        if (submenu != null && submenu->IsVisible)
            return submenu;

        var menu = GetAddon("ContextMenu");
        if (menu != null && menu->IsVisible)
            return menu;

        return null;
    }

    private static bool MenuVisible()
    {
        var menu = GetAddon("ContextMenu");
        return menu != null && menu->IsVisible;
    }

    private static bool SubmenuVisible()
    {
        var submenu = GetAddon("AddonContextSub");
        return submenu != null && submenu->IsVisible;
    }

    private static bool ConfirmVisible()
    {
        if (AddonVisible("SelectYesno") || AddonVisible("SelectYesNo"))
            return true;

        var agent = AgentContext.Instance();
        if (agent == null || agent->YesNoAddon == 0)
            return false;

        var module = RaptureAtkModule.Instance();
        if (module == null)
            return false;

        var addon = module->RaptureAtkUnitManager.GetAddonById((ushort)agent->YesNoAddon);
        return addon != null && addon->IsVisible;
    }

    private static bool AddonVisible(string name)
    {
        var addon = GetAddon(name);
        return addon != null && addon->IsVisible;
    }

    private static void CloseNativeMenus()
    {
        CloseAddon("AddonContextSub");
        CloseAddon("ContextMenu");
    }

    private static void CloseAddon(string name)
    {
        var addon = GetAddon(name);
        if (addon != null && addon->IsVisible)
            addon->FireCallbackInt(-1);
    }

    private static AtkUnitBase* GetAddon(string name)
    {
        var module = RaptureAtkModule.Instance();
        if (module == null)
            return null;

        var addon = module->RaptureAtkUnitManager.GetAddonByName(name);
        return addon != null && addon->IsReady ? addon : null;
    }

    private static string AddonText(uint rowId)
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Addon>();
            if (sheet != null && sheet.TryGetRow(rowId, out var row))
                return row.Text.ToString();
        }
        catch (Exception e)
        {
            Plugin.Log.Debug(e, "[Report] Unable to read addon text {Row}", rowId);
        }

        return string.Empty;
    }

    private static string Plain(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        try
        {
            return SeString.Parse(bytes).TextValue;
        }
        catch
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static string Trim(string text)
    {
        text = text.Replace('\n', ' ');
        return text.Length <= 120 ? text : text[..120];
    }

    private static void Log(string message, params object[] args) => Plugin.Log.Information(message, args);

    private static void Warn(string message, params object[] args) => Plugin.Log.Warning(message, args);

    private static bool Fail(string step, string reason)
    {
        Warn("[Report] {Step} failed: {Reason}. name={Name} world={World} contentId={ContentId} index={Index} menu={Menu} confirm={Confirm}",
            step, reason, PlayerName, WorldId, ContentId, LogIndex, MenuVisible(), ConfirmVisible());
        HideShownPanels();
        Cancel(false);
        WrapperUtil.AddNotification(Language.Context_ReportError, NotificationType.Warning);
        return false;
    }

    private static void Cancel(bool closeMenus)
    {
        if (closeMenus)
            CloseNativeMenus();

        Current = Step.Idle;
        FramesLeft = 0;
        PanelWaitLeft = 0;
        PlayerName = string.Empty;
        ContentId = 0;
        WorldId = 0;
        LogIndex = -1;
        LogLine = string.Empty;
        ClickIssued = false;
        SyntheticTried = false;
        ReleaseLink();
    }

    private static void ReleaseLink()
    {
        if (PayloadPin.IsAllocated)
            PayloadPin.Free();
        if (LinkMemory != 0)
        {
            Marshal.FreeHGlobal(LinkMemory);
            LinkMemory = 0;
        }
    }
}
