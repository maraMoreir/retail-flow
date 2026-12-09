using RetailFlow.DeviceManagement;
using RetailFlow.DeviceManagement.Contracts;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Modules;

public class DeviceManagementTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 8, 0, 0, TimeSpan.FromHours(-3));
    private static readonly StoreId Store = StoreId.From(Guid.CreateVersion7());
    private const string PublicKey = "MCowBQYDK2VwAyEAexamplepublickey";

    [Fact]
    public void Enroll_BindsTheDeviceToTheTokensStore()
    {
        var device = Device.Enroll(EnrollmentToken.Issue(Store, T0), PublicKey, T0.AddMinutes(5)).Value;

        Assert.Equal(Store, device.Store);
        Assert.Equal(DeviceStatus.Active, device.Status);
        Assert.Equal(PublicKey, device.PublicKey);
    }

    [Fact]
    public void AToken_EnrollsExactlyOneDevice()
    {
        var token = EnrollmentToken.Issue(Store, T0);
        Device.Enroll(token, PublicKey, T0);

        var second = Device.Enroll(token, PublicKey, T0);

        Assert.Equal("devices.token_already_used", second.Error.Code);
    }

    [Fact]
    public void AnExpiredToken_IsRejected()
    {
        var token = EnrollmentToken.Issue(Store, T0, TimeSpan.FromMinutes(30));

        var late = Device.Enroll(token, PublicKey, T0.AddMinutes(30));

        Assert.Equal("devices.token_expired", late.Error.Code);
    }

    [Fact]
    public void EnrollmentWithoutAPublicKey_IsRejected_AndDoesNotBurnTheToken()
    {
        var token = EnrollmentToken.Issue(Store, T0);

        Assert.Equal("devices.public_key_required", Device.Enroll(token, " ", T0).Error.Code);
        Assert.True(Device.Enroll(token, PublicKey, T0).IsSuccess);
    }

    [Fact]
    public void Tokens_AreUnguessable()
    {
        var a = EnrollmentToken.Issue(Store, T0).Value;
        var b = EnrollmentToken.Issue(Store, T0).Value;

        Assert.NotEqual(a, b);
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public void Revoke_IsOneWay()
    {
        var device = Device.Enroll(EnrollmentToken.Issue(Store, T0), PublicKey, T0).Value;

        Assert.True(device.Revoke(T0.AddDays(1)).IsSuccess);
        Assert.Equal("devices.revoked", device.Revoke(T0.AddDays(2)).Error.Code);
    }

    [Theory]
    [InlineData("3", ContractVerdict.Supported)]
    [InlineData("5", ContractVerdict.Supported)]
    [InlineData("2", ContractVerdict.UpgradeRequired)]
    [InlineData("6", ContractVerdict.Unknown)]
    [InlineData(null, ContractVerdict.Missing)]
    [InlineData("v5", ContractVerdict.Missing)]
    [InlineData("-1", ContractVerdict.Missing)]
    public void ContractWindow_ClassifiesTheDeclaredVersion(string? declared, ContractVerdict expected) =>
        Assert.Equal(expected, new ContractWindow(3, 5).Evaluate(declared));

    [Fact]
    public void AnInvertedWindow_IsAConfigurationError() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContractWindow(5, 3).Validate());
}
