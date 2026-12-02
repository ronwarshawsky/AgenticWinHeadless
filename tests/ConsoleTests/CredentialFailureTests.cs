using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BgDesk.Tests;

[TestClass]
public class CredentialFailureTests
{
    [TestMethod, Timeout(5000)]
    public void OnlyExplicitLogonFailureDiscardsSavedCredential()
    {
        Assert.IsTrue(CredentialFailure.ShouldForgetSaved(2055));
        Assert.IsFalse(CredentialFailure.ShouldForgetSaved(516));
        Assert.IsFalse(CredentialFailure.ShouldForgetSaved(264));
        Assert.IsFalse(CredentialFailure.ShouldForgetSaved(0));
        Assert.IsFalse(CredentialFailure.ShouldForgetSaved(8455));
    }
}
