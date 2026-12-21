using System.ComponentModel;
using System.Management.Automation;
using System.Net;
using Multiplex.PowerShell;
using Docs = Multiplex.Sites.Pushover.PushoverDocs;

namespace Multiplex.Sites.Pushover.PowerShell;

/// <summary>
/// The commands' shared plumbing: one client and one signed-in session per PowerShell process, and a failed call as a
/// PowerShell error that never holds a password, cookie, key or token.
/// </summary>
public abstract class PushoverCmdlet : PSCmdlet
{
    private static readonly Lazy<PushoverClient> SharedClient = new(() => new PushoverClient());
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The client the commands use; tests replace it.</summary>
    internal static Func<PushoverClient> ClientFactory { get; set; } = () => SharedClient.Value;

    /// <summary>
    /// Where the session lives: the session shared through Bitwarden Secrets Manager when this machine has Bitwarden
    /// access (#485), else this process only.
    /// </summary>
    internal static ISessionHolder Sessions { get; set; } = SessionHolders.ForSite("pushover");

    private static string? s_inUse;

    /// <summary>
    /// Forgets the session Pushover just refused, only while it is still the stored one: another machine or the server
    /// may already hold a working one.
    /// </summary>
    private static void ForgetRefused()
    {
        if (Volatile.Read(ref s_inUse) is { } refused) Sessions.ForgetRefusedAsync(refused, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>The session <c>Connect-Pushover</c> made, or null; null removes it.</summary>
    internal static PushoverSession? Session
    {
        get
        {
            var held = Sessions.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            Volatile.Write(ref s_inUse, held);
            return PushoverSession.FromJson(held);
        }
        set
        {
            if (value is null) Sessions.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();
            else Sessions.SaveAsync(value.ToJson(), CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    protected static PushoverClient Client => ClientFactory();

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    /// <summary>The signed-in session, or an error that says to run Connect-Pushover first.</summary>
    protected PushoverSession? RequireSession()
    {
        if (Session is { } session) return session;
        WriteError(new ErrorRecord(new InvalidOperationException("Not signed in to Pushover."), "Pushover.NotSignedIn",
            ErrorCategory.AuthenticationError, null) { ErrorDetails = new ErrorDetails("Not signed in to Pushover. Run Connect-Pushover first.") });
        return null;
    }

    /// <summary>Runs one client call; a failure becomes an error record in the client's own words.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        catch (PushoverException e)
        {
            if (e.Kind == PushoverFailureKind.SignedOut) ForgetRefused();
            WriteError(new ErrorRecord(e, "Pushover." + e.Kind, CategoryOf(e.Kind), target) { ErrorDetails = new ErrorDetails(e.Message) });
        }
        return null;
    }

    private static ErrorCategory CategoryOf(PushoverFailureKind kind) => kind switch
    {
        PushoverFailureKind.InvalidArgument => ErrorCategory.InvalidArgument,
        PushoverFailureKind.SignedOut => ErrorCategory.AuthenticationError,
        PushoverFailureKind.Refused => ErrorCategory.InvalidOperation,
        PushoverFailureKind.EmailNotVerified => ErrorCategory.PermissionDenied,
        PushoverFailureKind.Blocked => ErrorCategory.LimitsExceeded,
        _ => ErrorCategory.InvalidResult,
    };
}

[Cmdlet(VerbsCommunications.Connect, "Pushover")]
[OutputType(typeof(PushoverSignedIn))]
[Description(Docs.Connect)]
public sealed class ConnectPushoverCommand : PushoverCmdlet
{
    // No [Credential] transformation: it would prompt during binding for a plain string, before this command can
    // check that the session is able to ask, and block a non-interactive run.
    [Parameter(Position = 0, HelpMessage = Docs.Credential)]
    public PSCredential? Credential { get; set; }

    [Parameter(HelpMessage = Docs.TwoFactorCode)]
    public string? TwoFactorCode { get; set; }

    protected override void ProcessRecord()
    {
        var credential = Credential;
        if (credential is null)
        {
            if (!CanPrompt()) ThrowCredentialNeeded(null);
            try
            {
                credential = Host.UI.PromptForCredential("Pushover", "The Pushover account's e-mail address and password.", "", "pushover.net");
            }
            catch (Exception e) when (e is PSInvalidOperationException or NotImplementedException or InvalidOperationException)
            {
                ThrowCredentialNeeded(e);
            }
            if (credential is null) return;
        }

        // A new sign-in replaces the old session, even when it fails: later commands never act as an account by surprise.
        // A shared session stays until the new sign-in succeeds: removing it would sign out the server and every machine.
        if (!Sessions.IsShared) Session = null;

        var result = Run(ct => Client.SignInAsync(credential.UserName, credential.GetNetworkCredential().Password, TwoFactorCode, ct), credential.UserName);
        switch (result)
        {
            case PushoverSignInResult.SignedIn signedIn:
                Sessions.SaveSignInAsync(signedIn.Session.ToJson(), signedIn.Session.AccountId, CancellationToken.None).GetAwaiter().GetResult();
                WriteObject(new PushoverSignedIn(signedIn.Session.Email, signedIn.Session.AccountId));
                break;
            case PushoverSignInResult.NeedsTwoFactorCode more:
                WriteError(new ErrorRecord(new InvalidOperationException(more.Message), "Pushover.TwoFactorCodeNeeded",
                    ErrorCategory.AuthenticationError, credential.UserName)
                { ErrorDetails = new ErrorDetails(more.Message + " Run Connect-Pushover again with -TwoFactorCode.") });
                break;
            case PushoverSignInResult.Failed failed:
                WriteError(new ErrorRecord(new InvalidOperationException(failed.Message), "Pushover.SignInFailed",
                    ErrorCategory.AuthenticationError, credential.UserName) { ErrorDetails = new ErrorDetails(failed.Message) });
                break;
        }
    }

    private void ThrowCredentialNeeded(Exception? inner) =>
        ThrowTerminatingError(new ErrorRecord(new InvalidOperationException("No credential and no way to ask for one.", inner),
            "Pushover.CredentialNeeded", ErrorCategory.InvalidArgument, null)
        {
            ErrorDetails = new ErrorDetails("This session cannot ask for a password. Pass the account with -Credential (Get-Credential, or a PSCredential from a secret store)."),
        });

    /// <summary>
    /// Whether this session can ask for a password: not with input redirected, not under -NonInteractive, not in CI.
    /// </summary>
    private bool CanPrompt()
    {
        if (Console.IsInputRedirected) return false;
        if (Environment.GetEnvironmentVariable("CI") is { } ci && ci is not ("" or "0" or "false")) return false;
        var args = Environment.GetCommandLineArgs();
        if (args.Any(a => a.Equals("-NonInteractive", StringComparison.OrdinalIgnoreCase) || a.Equals("-noni", StringComparison.OrdinalIgnoreCase)))
            return false;
        return Host.UI is not null && Host.Name != "Default Host";
    }
}

/// <summary>Who <c>Connect-Pushover</c> signed in as. The account id is a hash of the user key, never the key.</summary>
public sealed record PushoverSignedIn(string Email, string AccountId);

[Cmdlet(VerbsCommon.Get, "PushoverDevice")]
[OutputType(typeof(PushoverDevice))]
[Description(Docs.GetDevices)]
public sealed class GetPushoverDeviceCommand : PushoverCmdlet
{
    protected override void ProcessRecord()
    {
        if (RequireSession() is not { } session) return;
        if (Run(ct => Client.GetAccountAsync(session, ct), null) is { } account)
            foreach (var device in account.Devices) WriteObject(device);
    }
}

[Cmdlet(VerbsCommon.Get, "PushoverApplication")]
[OutputType(typeof(PushoverApplicationSummary))]
[Description(Docs.GetApplications)]
public sealed class GetPushoverApplicationCommand : PushoverCmdlet
{
    protected override void ProcessRecord()
    {
        if (RequireSession() is not { } session) return;
        if (Run(ct => Client.GetAccountAsync(session, ct), null) is { } account)
            foreach (var app in account.Applications) WriteObject(app);
    }
}

[Cmdlet(VerbsLifecycle.Register, "PushoverDevice", SupportsShouldProcess = true)]
[OutputType(typeof(PushoverDeviceRegistration))]
[Description(Docs.RegisterDevice)]
public sealed class RegisterPushoverDeviceCommand : PushoverCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.DeviceName)]
    public string Name { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (RequireSession() is not { } session) return;
        if (!ShouldProcess($"Pushover account {session.Email}", $"Register desktop device '{Name}'")) return;
        if (Run(ct => Client.RegisterDesktopDeviceAsync(session, Name, ct), Name) is { } device) WriteObject(device);
    }
}

[Cmdlet(VerbsCommon.New, "PushoverApplication", SupportsShouldProcess = true)]
[OutputType(typeof(PushoverApplication))]
[Description(Docs.NewApplicationCommand)]
public sealed class NewPushoverApplicationCommand : PushoverCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.ApplicationName)]
    public string Name { get; set; } = "";

    [Parameter(HelpMessage = Docs.ApplicationDescription)]
    public string? Description { get; set; }

    [Parameter(HelpMessage = Docs.ApplicationUrl)]
    public string? Url { get; set; }

    [Parameter(HelpMessage = Docs.AcceptTermsSwitch)]
    public SwitchParameter AcceptTerms { get; set; }

    protected override void ProcessRecord()
    {
        if (RequireSession() is not { } session) return;
        if (!AcceptTerms)
        {
            WriteError(new ErrorRecord(new InvalidOperationException("Terms not accepted."), "Pushover.InvalidArgument", ErrorCategory.InvalidArgument, Name)
            {
                ErrorDetails = new ErrorDetails("Creating a Pushover application accepts Pushover's Terms of Service (https://pushover.net/terms) for it. Nothing was created. Run it again with -AcceptTerms when the account's owner accepts them."),
            });
            return;
        }
        if (!ShouldProcess($"Pushover account {session.Email}", $"Create application '{Name}' and accept Pushover's Terms of Service for it")) return;
        if (Run(ct => Client.CreateApplicationAsync(session, Name, Description, Url, AcceptTerms.IsPresent, ct), Name) is { } app) WriteObject(app);
    }
}
