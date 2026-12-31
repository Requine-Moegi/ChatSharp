using ChatTwo.Util;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace ChatTwo.GameFunctions;

public sealed unsafe class Context
{
    public static void InviteToNoviceNetwork(string name, ushort world)
    {
        // can specify content id if we have it, but there's no need
        InfoProxyNoviceNetwork.Instance()->InviteToNoviceNetwork(0, 0, world, name.ToTerminatedBytes());
    }

    public static void TryOn(uint itemId, byte stainId)
    {
        AgentTryon.TryOn(0xFF, itemId, stainId);
    }

    public static void LinkItem(uint itemId)
    {
        AgentChatLog.Instance()->LinkItem(itemId);
    }

    public static void LinkStatus(uint statusId)
    {
        AgentChatLog.Instance()->ContextStatusId = statusId;
    }

    public static void OpenItemComparison(uint itemId)
    {
        AgentItemComp.Instance()->CompareItem(0x4D, itemId, 0, 0);
    }

    public static void SearchForRecipesUsingItem(uint itemId)
    {
        AgentRecipeProductList.Instance()->SearchForRecipesUsingItem(itemId);
    }

    public static void SearchForItem(uint itemId)
    {
        ItemFinderModule.Instance()->SearchForItem(itemId);
    }

    public static bool TryExamine(uint entityId)
    {
        try
        {
            var agent = AgentInspect.Instance();
            if (agent == null || entityId == 0)
                return false;

            agent->ExamineCharacter(entityId);
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Unable to examine character");
            return false;
        }
    }

    /// <summary>
    /// Opens the game's Search Info viewer for another player.
    /// The CharacterData pointer has to stay valid after this call, so the target
    /// is kept in a static field rather than on the stack.
    /// </summary>
    public static bool TryViewSearchInfo(ulong contentId, ulong accountId, string name, ushort world)
    {
        if (contentId == 0 || string.IsNullOrWhiteSpace(name))
            return false;

        try
        {
            var agent = AgentDetail.Instance();
            if (agent == null)
                return false;

            SearchInfoTarget = default;
            SearchInfoTarget.ContentId = contentId;
            SearchInfoTarget.AccountId = accountId;
            SearchInfoTarget.HomeWorld = world;
            SearchInfoTarget.CurrentWorld = world;
            WriteName(ref SearchInfoTarget, name);

            fixed (InfoProxyCommonList.CharacterData* target = &SearchInfoTarget)
                agent->OpenForCharacterData(target);
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Unable to open search info");
            return false;
        }
    }

    /// <summary>
    /// Opens the game's player search window with the name field filled in.
    /// The window reads InfoProxySearch.Name when it opens.
    /// </summary>
    public static bool TrySearchForPlayer(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        try
        {
            var proxy = InfoProxySearch.Instance();
            var agents = AgentModule.Instance();
            if (proxy == null || agents == null)
                return false;

            proxy->NameString = name;
            var agent = agents->GetAgentByInternalId(AgentId.Search);
            if (agent == null)
                return false;

            agent->Show();
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Unable to open player search");
            return false;
        }
    }

    private static InfoProxyCommonList.CharacterData SearchInfoTarget;

    private static void WriteName(ref InfoProxyCommonList.CharacterData data, string name)
    {
        var bytes = name.ToTerminatedBytes();
        var dest = data.Name;
        dest.Clear();
        var count = Math.Min(bytes.Length, dest.Length);
        for (var i = 0; i < count; i++)
            dest[i] = bytes[i];
    }
}
