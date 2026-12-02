namespace BgDesk;

// IMsTscAxEvents.OnDisconnected: SSL_ERR_LOGON_FAILURE is 2055.
// Transport and service failures do not prove that a saved password is invalid.
internal static class CredentialFailure
{
    internal static bool ShouldForgetSaved(int disconnectReason) => disconnectReason == 2055;
}
