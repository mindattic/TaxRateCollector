using TaxRateCollector.Blazor.Services;

namespace TaxRateCollector.UnitTests.BlazorServiceTests;

public class ViewAsServiceTests
{
    [Test]
    public void EffectiveIsAdmin_ActualRole_FollowsActualIsAdmin()
    {
        var svc = new ViewAsService();
        Assert.That(svc.EffectiveIsAdmin(true), Is.True);
        Assert.That(svc.EffectiveIsAdmin(false), Is.False);
    }

    [TestCase(ViewAsRole.Subscriber)]
    [TestCase(ViewAsRole.Guest)]
    public void EffectiveIsAdmin_Impersonating_IsFalseEvenForAdmin(ViewAsRole role)
    {
        var svc = new ViewAsService { Role = role };
        Assert.That(svc.EffectiveIsAdmin(true), Is.False);
        Assert.That(svc.EffectiveIsAdmin(false), Is.False);
    }

    [Test]
    public void SettingRole_RaisesRoleChangedEachTime()
    {
        var svc = new ViewAsService();
        var raised = 0;
        svc.RoleChanged += () => raised++;

        svc.Role = ViewAsRole.Guest;
        svc.Role = ViewAsRole.Actual;

        Assert.That(raised, Is.EqualTo(2));
        Assert.That(svc.Role, Is.EqualTo(ViewAsRole.Actual));
    }

    [Test]
    public void SettingRole_WithNoSubscriber_DoesNotThrow()
    {
        Assert.DoesNotThrow(() => new ViewAsService { Role = ViewAsRole.Subscriber });
    }

    [TestCase("CA")]
    [TestCase("ca")]
    [TestCase("Ny")]
    [TestCase("fl")]
    public void DemoSubscribedStateCodes_ContainsCoastalStatesCaseInsensitively(string code)
    {
        Assert.That(ViewAsService.DemoSubscribedStateCodes.Contains(code), Is.True);
    }

    [TestCase("TX")]
    [TestCase("tx")]
    [TestCase("CO")]
    [TestCase("")]
    public void DemoSubscribedStateCodes_ExcludesInlandStates(string code)
    {
        Assert.That(ViewAsService.DemoSubscribedStateCodes.Contains(code), Is.False);
    }
}
