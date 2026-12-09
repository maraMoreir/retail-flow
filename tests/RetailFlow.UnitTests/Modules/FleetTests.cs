using System.Security.Cryptography;
using RetailFlow.DeviceManagement;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Modules;

public class FleetTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);

    // --- proof of possession --------------------------------------------------------

    [Fact]
    public void AProof_SignedWithTheDevicesKey_Verifies()
    {
        using var key = DeviceProof.NewKey();
        var device = Guid.CreateVersion7();
        var proof = DeviceProof.Sign(key, device, Now, "n-1");

        Assert.True(DeviceProof.Verify(DeviceProof.PublicKeyOf(key), device, Now, "n-1", proof, Now.AddSeconds(30)));
    }

    [Fact]
    public void AnOldProof_AnotherDevice_OrAnotherKey_DoNotVerify()
    {
        using var key = DeviceProof.NewKey();
        using var thief = DeviceProof.NewKey();
        var device = Guid.CreateVersion7();
        var proof = DeviceProof.Sign(key, device, Now, "n-1");
        var publicKey = DeviceProof.PublicKeyOf(key);

        Assert.False(DeviceProof.Verify(publicKey, device, Now, "n-1", proof, Now.AddMinutes(3)));           // replayed later
        Assert.False(DeviceProof.Verify(publicKey, Guid.CreateVersion7(), Now, "n-1", proof, Now));         // another device id
        Assert.False(DeviceProof.Verify(publicKey, device, Now, "n-1", DeviceProof.Sign(thief, device, Now, "n-1"), Now)); // another key
        Assert.False(DeviceProof.Verify(publicKey, device, Now, "n-1", "not-base64!", Now));
    }

    // --- release signature ------------------------------------------------------------

    [Fact]
    public void AReleaseSignedByThePublisher_Verifies_AndATamperedOneDoesNot()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pinned = Convert.ToBase64String(publisher.ExportSubjectPublicKeyInfo());
        var sha = ReleaseSignature.Sha256Of(new MemoryStream([1, 2, 3]));
        var release = new Release("5.4.0", new Uri("https://cdn.test/edge-5.4.0.zip"), sha, ReleaseSignature.Sign(publisher, "5.4.0", sha));

        Assert.True(ReleaseSignature.Verify(pinned, release));
        Assert.False(ReleaseSignature.Verify(pinned, release with { Version = "5.4.1" }));
        Assert.False(ReleaseSignature.Verify(pinned, release with { Sha256 = ReleaseSignature.Sha256Of(new MemoryStream([9])) }));
    }

    // --- rollout ----------------------------------------------------------------------

    private static Rollout At(Ring ring, TimeSpan ago) => new(new Release("5.4.0", new Uri("https://cdn.test/p.zip"), "abc", "sig"), ring, Now - ago);

    [Fact]
    public void Promotion_WaitsForTheRingsDwell()
    {
        Assert.False(RolloutPolicy.CanPromote(At(Ring.Pilot, TimeSpan.FromDays(2)), new RingHealth(10, 10, 0), Now).Promote);
        Assert.True(RolloutPolicy.CanPromote(At(Ring.Pilot, TimeSpan.FromDays(3)), new RingHealth(10, 10, 0), Now).Promote);
    }

    [Fact]
    public void Promotion_WaitsForEveryDeviceInTheRing()
    {
        Assert.False(RolloutPolicy.CanPromote(At(Ring.Early, TimeSpan.FromDays(4)), new RingHealth(50, 40, 0), Now).Promote);
    }

    [Fact]
    public void ABadRelease_StopsAtTheRingThatFoundIt()
    {
        var (promote, why) = RolloutPolicy.CanPromote(At(Ring.Early, TimeSpan.FromDays(4)), new RingHealth(50, 47, 3), Now);

        Assert.False(promote);
        Assert.Contains("stops here", why, StringComparison.Ordinal);
    }

    [Fact]
    public void Rings_AreStableForADevice_AndAboutTenPercentEarly()
    {
        var devices = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid()).ToList();
        var early = devices.Count(d => RolloutPolicy.RingFor(d, false, false) == Ring.Early);

        Assert.InRange(early, 120, 280);
        Assert.All(devices.Take(20), d => Assert.Equal(RolloutPolicy.RingFor(d, false, false), RolloutPolicy.RingFor(d, false, false)));
        Assert.Equal(Ring.Pilot, RolloutPolicy.RingFor(devices[0], false, pilotStore: true));
    }

    // --- A1 lifecycle -----------------------------------------------------------------

    [Theory]
    [InlineData(90, CertificateStage.Valid)]
    [InlineData(60, CertificateStage.BuyRenewal)]
    [InlineData(30, CertificateStage.Distribute)]
    [InlineData(15, CertificateStage.Escalate)]
    [InlineData(0, CertificateStage.Expired)]
    public void TheCertificateCalendar_StartsTwoMonthsOut(int daysLeft, CertificateStage expected) =>
        Assert.Equal(expected, CertificateLifecycle.Assess(Now.AddDays(daysLeft), Now));

    // --- check-in -----------------------------------------------------------------------

    private static Device Enrolled() => Device.Enroll(EnrollmentToken.Issue(StoreId.From(Guid.CreateVersion7()), Now), "pk", Now).Value;

    [Fact]
    public void TheSameDeviceFromTwoOrigins_InMinutes_IsSuspected()
    {
        var device = Enrolled();
        device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "200.1.1.1", Now);

        var other = device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "177.9.9.9", Now.AddMinutes(2)).Value;
        var later = device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "200.1.1.1", Now.AddHours(1)).Value;

        Assert.True(other.CloneSuspected);
        Assert.False(later.CloneSuspected); // the store's link changed address an hour later - normal
    }

    [Fact]
    public void ARevokedDevice_CannotCheckIn()
    {
        var device = Enrolled();
        device.Revoke(Now);

        Assert.Equal("devices.revoked", device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "200.1.1.1", Now).Error.Code);
    }

    [Fact]
    public void ADeviceSilentForDays_IsFlagged()
    {
        var device = Enrolled();
        device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "200.1.1.1", Now);

        Assert.False(device.IsSilent(Now.AddDays(1)));
        Assert.True(device.IsSilent(Now.AddDays(4)));
        Assert.True(device.CheckIn("5.4.0", 1, UpdateStatus.Idle, "200.1.1.1", Now.AddDays(4)).Value.WasSilent);
    }
}
