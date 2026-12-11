namespace SpireAutopilot;

internal enum ApprovalChoice { Always, Once, Deny }
internal enum ApprovalState { Pending, Allowed, Denied }
internal sealed record AutomationProposal(string Scope, string Key, string Title, string Reason, object? Context = null);

public partial class AutopilotHost
{
    private AutomationProposal? currentProposal;
    private ApprovalState proposalState;

    private ApprovalState Authorize(AutomationProposal proposal, bool forcePrompt = false)
    {
        if (!forcePrompt && !config.AdvisorMode) return ApprovalState.Allowed;
        if (currentProposal?.Key == proposal.Key && currentProposal.Scope == proposal.Scope) return proposalState;
        if (!forcePrompt && AllowedScopes.Contains(proposal.Scope, StringComparer.Ordinal))
        {
            ClearApproval();
            return ApprovalState.Allowed;
        }

        currentProposal = proposal;
        proposalState = ApprovalState.Pending;
        string prompt = proposal.Scope switch
        {
            var scope when scope.StartsWith("shop:", StringComparison.Ordinal) => "授权这次购物计划",
            "upgrade:cards" => "授权整次升级计划",
            var scope when scope.StartsWith("combat:", StringComparison.Ordinal) && scope.EndsWith("potion", StringComparison.Ordinal) => "授权战斗操作 · 含用药",
            var scope when scope.StartsWith("combat:", StringComparison.Ordinal) => "授权当前战斗建议",
            _ => "授权当前建议"
        };
        panel.SetApproval(prompt, answer =>
        {
            if (exiting || !ReferenceEquals(currentProposal, proposal) || proposalState != ApprovalState.Pending) return;
            if (answer == ApprovalChoice.Always && !RememberApproval(proposal.Scope)) return;
            proposalState = answer == ApprovalChoice.Deny ? ApprovalState.Denied : ApprovalState.Allowed;
            panel.SetApproval("", null);
            nextPoll = clock;
            if (proposalState == ApprovalState.Denied) SetStatus("由你操作");
        });
        return proposalState;
    }

    private string[] AllowedScopes => config.AdvisorAllowedScopes ?? [];

    private bool SaveAdvisorPermissions(string[] scopes)
    {
        var previous = config.AdvisorAllowedScopes;
        config.AdvisorAllowedScopes = scopes;
        try { config.Save(ConfigPath); return true; }
        catch (Exception ex)
        {
            config.AdvisorAllowedScopes = previous;
            SetStatus("授权保存失败：" + ex.Message);
            return false;
        }
    }

    private bool RememberApproval(string scope) => AllowedScopes.Contains(scope, StringComparer.Ordinal)
        || SaveAdvisorPermissions([.. AllowedScopes, scope]);

    private void ResetPermissions()
    {
        if (SaveAdvisorPermissions([]))
        {
            ClearApproval();
            SetStatus("顾问长期授权已清除");
        }
    }

    private void ClearApproval()
    {
        if (currentProposal == null) return;
        currentProposal = null;
        panel.SetApproval("", null);
    }

    private bool IsCombatApproval() => currentProposal?.Scope.StartsWith("combat:", StringComparison.Ordinal) == true;

    private static string NonCombatApprovalScope(DecisionFrame frame, LegalAction action) => frame.Scene + ":" + action.Kind;
}
