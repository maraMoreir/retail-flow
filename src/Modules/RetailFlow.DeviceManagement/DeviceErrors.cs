using RetailFlow.SharedKernel.Results;

namespace RetailFlow.DeviceManagement;

public static class DeviceErrors
{
    public static readonly Error TokenExpired = Error.Validation(
        "devices.token_expired", "The enrollment token has expired. Ask the Admin for a new one.");

    public static readonly Error TokenAlreadyUsed = Error.Conflict(
        "devices.token_already_used", "The enrollment token was already used. Each token enrolls exactly one device.");

    public static readonly Error PublicKeyRequired = Error.Validation(
        "devices.public_key_required", "Enrollment needs the device's public key. The private key never leaves the device.");

    public static readonly Error Revoked = Error.Conflict(
        "devices.revoked", "The device was revoked.");
}
