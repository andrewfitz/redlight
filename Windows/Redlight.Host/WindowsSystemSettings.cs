using Redlight.Client;
using Redlight.Engine;
using Redlight.Services;

namespace Redlight.Host;

internal sealed class WindowsSystemSettings(Action requestUpdate) : ISystemSettings
{
    public bool CanUpdate => true;
    public void RequestUpdate() => requestUpdate();

    public string Appearance => WindowsAppearance.IsDark ? "dark" : "light";
    public LoginStatus Login
    {
        get
        {
            if (!ProductProfile.IsDefault)
                return new(false, false);
            var startup = LoginStartup.GetStatus();
            return new(startup.Enabled, startup.RequiresApproval);
        }
    }

    public void SetAppearance(string appearance) => WindowsAppearance.SetDark(appearance == "dark");

    public void SetLogin(bool enabled)
    {
        if (!ProductProfile.IsDefault)
            throw new InvalidOperationException("Windows sign-in startup is available for Redlight's default profile.");
        LoginStartup.SetEnabled(enabled, Path.Combine(AppContext.BaseDirectory, RedlightClient.HostExecutable));
    }
}
