using System.Security.Claims;
using AIKernel.Hosting;
using AIKernel.Abstractions.Security;
using AIKernel.Dtos.Context;
using AIKernel.Dtos.Security;
using AIKernel.Enums;

namespace ConfiguredInference;

// This local CLI creates its own principal. A network host should use its real identity and policy services.
internal sealed class ConsoleAuthorization(InferenceSettings settings) : IGuard, IPdp
{
    private const string IdentityName = "configured-inference-cli";
    private const string AuthenticationType = "local-console";

    internal static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, IdentityName)], AuthenticationType));

    public Task<AccessDecision> EvaluateAsync(AccessRequest request)
    {
        var identity = request.Principal.Identity;
        bool permitted = identity is { IsAuthenticated: true, AuthenticationType: AuthenticationType, Name: IdentityName } &&
            request.Environment?.GetValueOrDefault("rootRomId") == ConsoleRom.Id.Value &&
            request.Environment.GetValueOrDefault("requestedModelId") == settings.ModelId &&
            IsOperationAllowed(request.Action, request.Resource);
        return Task.FromResult(new AccessDecision { Allowed = permitted, Reason = "Local console policy" });
    }

    public Task<bool> CanExecuteAsync(IPrincipal principal, string action, string resource) =>
        Task.FromResult(principal.GetId() == IdentityName && IsOperationAllowed(action, resource));

    public async Task<GuardAction> EnforceAsync(IPrincipal principal, string action, string resource)
        => await CanExecuteAsync(principal, action, resource) ? GuardAction.Continue : GuardAction.Block;

    private bool IsOperationAllowed(string action, string resource) =>
        (action == "vfs.open" && resource == ConsoleRom.ProviderId) ||
        (action == "model.execute" && resource == DenseModelHostingExtensions.GetProviderId(settings.ModelId));

    public Task<bool> CanAccessContextAsync(IPrincipal principal, UnifiedContextDto contract) => Task.FromResult(false);
    public Task<bool> CanReadAsync(IPrincipal principal, string resource) => Task.FromResult(false);
    public Task<bool> CanWriteAsync(IPrincipal principal, string resource) => Task.FromResult(false);
    public Task<GuardAction> OnFailureModeDetectedAsync(FailureMode mode, string context) => Task.FromResult(GuardAction.Block);
    public void AddPolicy(IPolicy policy) => throw new NotSupportedException("The sample has one fixed console policy.");
    public bool RemovePolicy(string policyId) => false;
    public IReadOnlyList<IPolicy> GetPolicies() => [];
    public Task<PolicyEvaluationResult> EvaluatePoliciesAsync(UnifiedContextDto contract) => throw new NotSupportedException();
}
