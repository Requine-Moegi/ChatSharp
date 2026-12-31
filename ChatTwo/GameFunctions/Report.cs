using System.Runtime.InteropServices;
using System.Text;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiNotification;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace ChatTwo.GameFunctions;

/// <summary>
/// Opens the game's own Report RMT confirmation for a chat line.
/// The native ChatLog panels stay hidden, but they still hold the rendered
/// links. HandleLinkClick on the matching player link builds the same chat
/// context menu vanilla uses, and that menu is what binds the report to the
/// original RaptureLogModule entry.
/// </summary>
public static unsafe class Report
{
    private const int AddonReport = 10870;
    private const int AddonReportRmt = 10874;
    private const int MaxLinkNodes = 4096;
    private const int TimeoutFrames = 90;

    private enum Step
    {
        Idle,
        OpenMenu,
        ChooseReport,
        ChooseRmt,
        WaitForConfirm,
    }

    private static Step Current;
    private static int FramesLeft;
    private static string PlayerName = string.Empty;
    private static ulong ContentId;
    private static ushort WorldId;
    private static int LogIndex = -1;
    private static string LogLine = string.Empty;
    private static bool ShownPanel;
    private static bool ClickIssued;

    public static bool TryBegin(Message message, string playerName, ushort worldId)
    {
        Cancel(false);

        if (string.IsNullOrWhiteSpace(playerName))
            return Fail(Language.Context_ReportError);

        if (LogViewer.MemberFunctionPointers.HandleLinkClick == null)
            return Fail(Language.Context_ReportUnavailable);

        if (!TryResolveLogIndex(message, playerName, out var logIndex, out var logLine))
            return Fail(Language.Context_ReportError);

        PlayerName = playerName;
        ContentId = message.ContentId;
        WorldId = worldId;
        LogIndex = logIndex;
        LogLine = logLine;
        Current = Step.OpenMenu;
        FramesLeft = TimeoutFrames;

        // The click can finish on this frame when the native menu opens immediately.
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
            Plugin.Log.Warning(e, "Unable to open the game report flow");
            Fail(Language.Context_ReportError);
        }
    }

    private static void OpenNativeMenu()
    {
        if (ClickIssued)
        {
            if (!MenuVisible() && !ConfirmVisible())
                return;
        }
        else
        {
            if (!TryFindPlayerLink(out var panel, out var link))
            {
                // A hidden panel can skip building its link list. Show the panels for this click only.
                if (!ShownPanel && TryShowPanelForClick())
                    return;

                Fail(Language.Context_ReportError);
                return;
            }

            var viewer = &panel->LogViewer;
            viewer->HandleLinkClick(link);
            ClickIssued = true;
            HideShownPanel();

            if (!MenuVisible() && !ConfirmVisible())
                return;
        }

        if (!MenuTargetsPlayer())
        {
            CloseNativeMenus();
            Fail(Language.Context_ReportError);
            return;
        }

        Current = Step.ChooseReport;
        ChooseReport();
    }

    private static void ChooseReport()
    {
        if (ConfirmVisible())
        {
            Finish();
            return;
        }

        if (!MenuVisible())
            return;

        if (TrySelectLabel(AddonText(AddonReportRmt), "Report RMT Activity"))
        {
            Current = Step.WaitForConfirm;
            return;
        }

        if (!TrySelectLabel(AddonText(AddonReport), "Report"))
            return;

        Current = Step.ChooseRmt;
    }

    private static void ChooseRmt()
    {
        if (ConfirmVisible())
        {
            Finish();
            return;
        }

        if (!SubmenuVisible() && !MenuVisible())
            return;

        if (!TrySelectLabel(AddonText(AddonReportRmt), "Report RMT Activity"))
            return;

        Current = Step.WaitForConfirm;
    }

    private static void WaitForConfirm()
    {
        if (!ConfirmVisible())
            return;

        Finish();
    }

    private static void Finish()
    {
        CloseNativeMenus();
        Cancel(false);
    }

    private static void Timeout()
    {
        HideShownPanel();
        if (ConfirmVisible())
        {
            Finish();
            return;
        }

        // Leave the real menu up so the player can finish Report themselves.
        if (MenuVisible() || SubmenuVisible())
        {
            WrapperUtil.AddNotification(Language.Context_ReportMenuOpen, NotificationType.Info);
            Cancel(false);
            return;
        }

        Fail(Language.Context_ReportError);
    }

    private static bool TryResolveLogIndex(Message message, string playerName, out int logIndex, out string logLine)
    {
        logIndex = -1;
        logLine = string.Empty;

        var module = RaptureLogModule.Instance();
        if (module == null)
            return false;

        if (message.LogMessageIndex is int stored && StoredEntryMatches(module, stored, message, playerName))
        {
            logIndex = stored;
            logLine = ReadLogLine(module, stored);
            return true;
        }

        var count = (int)module->GetLogMessageCount();
        if (count <= 0)
            return false;

        var current = (int)module->GetCurrentLogIndex();
        var bestIndex = -1;
        var bestScore = int.MinValue;
        var ties = 0;

        // Walk backward from the newest entry. GetLogMessageDetail rejects indices the buffer no longer holds.
        for (var offset = 0; offset <= count; offset++)
        {
            var index = current - offset;
            if (index < 0)
                break;

            if (!EntryMatches(module, index, message, playerName))
                continue;

            var score = ScoreEntry(module, index, message);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = index;
                ties = 1;
            }
            else if (score == bestScore)
            {
                ties++;
            }
        }

        if (bestIndex < 0 || ties != 1 || bestScore < 2)
            return false;

        logIndex = bestIndex;
        logLine = ReadLogLine(module, bestIndex);
        return true;
    }

    private static bool StoredEntryMatches(RaptureLogModule* module, int index, Message message, string playerName)
    {
        if (!module->GetLogMessageDetail(index, out var sender, out var body, out _, out _, out _, out _))
            return false;

        if (!Plain(sender).Contains(playerName, StringComparison.Ordinal))
            return false;

        if (message.ContentId != 0 && TrySource(module, index, out var source) && source.ContentId != 0)
            return source.ContentId == message.ContentId;

        return ContentMatches(message, body);
    }

    private static bool EntryMatches(RaptureLogModule* module, int index, Message message, string playerName)
    {
        if (!module->GetLogMessageDetail(index, out var sender, out var body, out _, out _, out _, out var timestamp))
            return false;

        var senderText = Plain(sender);
        if (!senderText.Contains(playerName, StringComparison.Ordinal))
            return false;

        if (message.ContentId != 0 && TrySource(module, index, out var source) && source.ContentId != 0 && source.ContentId != message.ContentId)
            return false;

        if (!ContentMatches(message, body))
            return false;

        if (timestamp > 1_000_000_000)
        {
            var delta = Math.Abs(timestamp - message.Date.ToUnixTimeSeconds());
            if (delta > 60)
                return false;
        }

        return true;
    }

    private static bool ContentMatches(Message message, byte[] body)
    {
        var content = message.ContentSource.TextValue;
        var bodyText = Plain(body);
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(bodyText))
            return false;

        return bodyText.Contains(content, StringComparison.Ordinal) || content.Contains(bodyText, StringComparison.Ordinal);
    }

    private static int ScoreEntry(RaptureLogModule* module, int index, Message message)
    {
        var score = 0;
        if (message.ContentId != 0 && TrySource(module, index, out var source) && source.ContentId == message.ContentId)
            score += 4;

        if (module->GetLogMessageDetail(index, out _, out var body, out _, out _, out _, out var timestamp))
        {
            var content = message.ContentSource.TextValue;
            if (!string.IsNullOrWhiteSpace(content) && Plain(body).Contains(content, StringComparison.Ordinal))
                score += 2;

            if (timestamp > 1_000_000_000 && Math.Abs(timestamp - message.Date.ToUnixTimeSeconds()) <= 2)
                score += 1;
        }

        return score;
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

    private static bool TryFindPlayerLink(out AddonChatLogPanel* panel, out LinkData* link)
    {
        panel = null;
        link = null;
        var bestScore = int.MinValue;
        var ties = 0;

        for (var i = 0; i < 4; i++)
        {
            var candidate = GetPanel(i);
            if (candidate == null || candidate->ChatText == null || candidate->ChatText->LinkData == null)
                continue;

            var text = candidate->ChatText;
            var node = text->LinkData->First.Value;
            var guard = 0;
            while (node != null && guard++ < MaxLinkNodes)
            {
                var data = node->Value.Value;
                node = node->Next;
                if (data == null || data->LinkType != 0 || !PayloadContains(data, PlayerName))
                    continue;

                if (!WorldMatches(data))
                    continue;

                var score = ScoreLink(text, data);
                if (score > bestScore)
                {
                    bestScore = score;
                    panel = candidate;
                    link = data;
                    ties = 1;
                }
                else if (score == bestScore)
                {
                    ties++;
                }
            }
        }

        // A unique name on the visible native log is enough. Repeated names need the log line.
        if (link == null)
            return false;
        if (ties == 1 && bestScore >= 1)
            return true;
        return bestScore >= 4 && ties == 1;
    }

    private static int ScoreLink(AtkTextNode* text, LinkData* link)
    {
        var score = 1;
        if (link->LinkIndex == (ushort)LogIndex || link->LinkIndex == LogIndex)
            score += 4;

        var line = LineText(text, link);
        if (line.Length == 0 || LogLine.Length == 0)
            return score;

        if (line.Contains(LogLine, StringComparison.Ordinal) || LogLine.Contains(line, StringComparison.Ordinal))
            score += 3;
        else if (line.Contains(PlayerName, StringComparison.Ordinal) && SharesContent(line, LogLine))
            score += 2;

        return score;
    }

    private static bool SharesContent(string line, string logLine)
    {
        var content = logLine.Replace(PlayerName, string.Empty, StringComparison.Ordinal).Trim();
        return content.Length >= 4 && line.Contains(content, StringComparison.Ordinal);
    }

    private static bool WorldMatches(LinkData* link)
    {
        if (WorldId == 0)
            return true;

        // Character links store the world id in one of the payload parameters.
        if (link->UIntValue1 == WorldId || link->UIntValue2 == WorldId || link->UIntValue3 == WorldId)
            return true;

        // If none of the parameters looks like a world id, keep the name match.
        return !LooksLikeWorld(link->UIntValue1) && !LooksLikeWorld(link->UIntValue2) && !LooksLikeWorld(link->UIntValue3);
    }

    private static bool LooksLikeWorld(uint value)
    {
        return value != 0 && Sheets.WorldSheet.HasRow(value);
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
                if (link->Payload[i + j] != needle[j])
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

        ((AddonContextMenu*)addon)->OnMenuSelected(index, 0);
        return true;
    }

    private static int FindLabelIndex(AtkUnitBase* addon, string localized, string fallback)
    {
        var list = FindList(addon);
        if (list == null)
            return -1;

        var count = list->GetItemCount();
        for (var i = 0; i < count; i++)
        {
            var label = list->GetItemLabel(i).ToString();
            if (LabelMatches(label, localized, fallback))
                return i;
        }

        return -1;
    }

    private static bool LabelMatches(string label, string localized, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label))
            return false;

        label = NormalizeLabel(label);
        if (!string.IsNullOrWhiteSpace(localized) && label.Equals(NormalizeLabel(localized), StringComparison.OrdinalIgnoreCase))
            return true;
        return label.Equals(fallback, StringComparison.OrdinalIgnoreCase);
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
            return false;

        var target = agent->TargetName.ToString();
        if (!string.IsNullOrEmpty(target) && !target.Contains(PlayerName, StringComparison.Ordinal))
            return false;

        if (ContentId != 0 && agent->TargetContentId != 0 && agent->TargetContentId != ContentId)
            return false;

        return true;
    }

    private static bool TryShowPanelForClick()
    {
        var shown = false;
        for (var i = 0; i < 4; i++)
        {
            var panel = GetPanel(i);
            if (panel == null)
                continue;

            panel->IsVisible = true;
            shown = true;
        }

        ShownPanel = shown;
        return shown;
    }

    private static void HideShownPanel()
    {
        if (!ShownPanel)
            return;

        ShownPanel = false;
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
        var yesNo = GetAddon("SelectYesno");
        return yesNo != null && yesNo->IsVisible;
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
            Plugin.Log.Debug(e, "Unable to read addon text {Row}", rowId);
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

    private static bool Fail(string message)
    {
        HideShownPanel();
        Cancel(false);
        WrapperUtil.AddNotification(message, NotificationType.Warning);
        return false;
    }

    private static void Cancel(bool closeMenus)
    {
        if (closeMenus)
            CloseNativeMenus();

        Current = Step.Idle;
        FramesLeft = 0;
        PlayerName = string.Empty;
        ContentId = 0;
        WorldId = 0;
        LogIndex = -1;
        LogLine = string.Empty;
        ClickIssued = false;
    }
}
