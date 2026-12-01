using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;

namespace Scaler.Wpf.ViewModels;

/// <summary>How the saved sign-in of a tenant answered when last asked.</summary>
public enum SignInCheck
{
    None,
    Checking,
    SignedIn,
    SignInNeeded,
    Unknown,
}

/// <summary>
/// A tenant on the sign-in screen: how the app reads it now, and what can be changed.
/// Showing the other method changes nothing; only the buttons do.
/// </summary>
public sealed partial class TenantRow(string tenantId) : ObservableObject
{
    [ObservableProperty]
    private string _label = $"Tenant {tenantId}";

    /// <summary>0 shows the Azure CLI, 1 the app registration.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsOwn), nameof(ShowsCli))]
    private int _methodIndex;

    /// <summary>The client ID in the box, saved or not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint), nameof(HasHint), nameof(CanSignIn), nameof(CanCreate))]
    private string _clientId = "";

    /// <summary>What the settings hold for the tenant.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSaved), nameof(UsesRegistration), nameof(CanSwitchToCli), nameof(CanAddRegistration),
        nameof(CliText), nameof(Hint), nameof(HasHint), nameof(Result), nameof(State),
        nameof(CanSignIn), nameof(CanCreate))]
    private AccountSettings? _saved;

    /// <summary>The Azure CLI session of the tenant, when there is one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CliKnows), nameof(NeedsLogin), nameof(CanSwitchToCli), nameof(CliText),
        nameof(Result), nameof(State))]
    private SubscriptionInfo? _cli;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Result), nameof(State), nameof(CanSignIn), nameof(CanCreate))]
    private SignInCheck _check;

    /// <summary>A sign-in started here, which says more than the saved state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Result), nameof(State), nameof(CanSignIn), nameof(CanCreate))]
    private string? _attempt;

    [ObservableProperty]
    private string? _message;

    /// <summary>True while a browser sign-in is open for this tenant.</summary>
    [ObservableProperty]
    private bool _isWaiting;

    /// <summary>Set when another tenant depends on the same registration.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShared), nameof(CanCreate))]
    private string? _shared;

    public string TenantId { get; } = tenantId;

    public bool ShowsOwn => MethodIndex == 1;

    public bool ShowsCli => !ShowsOwn;

    public bool IsSaved => Saved is not null;

    public bool UsesRegistration => Saved?.UsesRegistration == true;

    public bool CliKnows => Cli is not null;

    public bool NeedsLogin => !CliKnows;

    public bool CanSwitchToCli => UsesRegistration && CliKnows;

    public bool CanAddRegistration => !UsesRegistration;

    public bool IsShared => Shared is not null;

    /// <summary>Nothing is left to sign in to while the saved sign-in answers.</summary>
    public bool CanSignIn => !IsSignedIn;

    // A tenant on a shared registration may still create one of its own.
    public bool CanCreate => !IsSignedIn || IsShared;

    // Signed in with the very client ID in the box.
    private bool IsSignedIn =>
        UsesRegistration
        && Check == SignInCheck.SignedIn
        && Attempt is null
        && string.Equals(Saved!.ClientId, ClientId.Trim(), StringComparison.OrdinalIgnoreCase);

    public string LoginCommand => $"az login --tenant {TenantId}";

    public string CliText => (UsesRegistration, CliKnows) switch
    {
        (true, true) => "The app reads this tenant with its registration now.",
        (true, false) => "The app reads this tenant with its registration. To switch, first sign in the Azure CLI:",
        (false, true) => "The app reads this tenant with the Azure CLI.",
        _ => "The Azure CLI has no session for this tenant. To read it, run:",
    };

    public string? Hint =>
        !Guid.TryParse(ClientId.Trim(), out _)
        || (UsesRegistration && string.Equals(Saved!.ClientId, ClientId.Trim(), StringComparison.OrdinalIgnoreCase))
            ? null
            : "Sign in to start using this client ID.";

    public bool HasHint => Hint is not null;

    public string Result => Attempt ?? (UsesRegistration
        ? Check switch
        {
            SignInCheck.Checking => "Registration: checking…",
            SignInCheck.SignedIn => "Registration: signed in",
            SignInCheck.SignInNeeded => "Registration: sign-in needed",
            SignInCheck.Unknown => "Registration: could not check",
            _ => "Registration: saved",
        }
        : CliKnows ? "Azure CLI" : "Not read");

    public CheckState State
    {
        get
        {
            if (Attempt is not null)
            {
                return IsWaiting ? CheckState.Info : CheckState.Attention;
            }

            if (!UsesRegistration)
            {
                return CliKnows ? CheckState.Ok : CheckState.Info;
            }

            return Check switch
            {
                SignInCheck.SignedIn => CheckState.Ok,
                SignInCheck.SignInNeeded => CheckState.Attention,
                _ => CheckState.Info,
            };
        }
    }

    // Only shows the registration side; signing in there is what saves it.
    [RelayCommand]
    private void ShowRegistration() => MethodIndex = 1;

    partial void OnIsWaitingChanged(bool value) => OnPropertyChanged(nameof(State));
}
