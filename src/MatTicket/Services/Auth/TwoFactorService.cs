using MatTicket.Configuration;
using MatTicket.Core.Security;
using MatTicket.Data;
using MatTicket.Data.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace MatTicket.Services.Auth;

public sealed record TwoFactorEnrollment(string Secret, string Uri, string QrSvg);

/// <summary>
/// The second factor (TOTP): enrolment with a QR code, the check at sign-in, ten recovery codes (shown once, kept as hashes).
/// A code works once: the time step of the last accepted code is stored.
/// </summary>
public sealed class TwoFactorService(MtDbContext db, SecretProtector secrets, TimeProvider clock, SessionCache cache, SignInService signIn)
{
    public const string Issuer = "MatTicket";

    private const int RecoveryCodeCount = 10;

    /// <summary>Starts (or restarts) the enrolment: a new secret that counts only after the first valid code.</summary>
    public async Task<TwoFactorEnrollment> BeginEnrollmentAsync(User user, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.Include(t => t.RecoveryCodes).FirstOrDefaultAsync(t => t.UserId == user.Id, ct);
        if (totp is { IsConfirmed: true })
        {
            throw new InvalidOperationException("The second factor is already set up.");
        }

        var secret = Totp.NewSecret();
        if (totp is null)
        {
            totp = new UserTotp { UserId = user.Id };
            db.UserTotp.Add(totp);
        }

        totp.Secret = secrets.Protect(secret);
        totp.LastUsedStep = 0;
        await db.SaveChangesAsync(ct);
        return Describe(user, secret);
    }

    /// <summary>The secret and QR code of an enrolment that is under way (the page shows them again after a wrong code).</summary>
    public async Task<TwoFactorEnrollment?> PendingAsync(User user, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.FirstOrDefaultAsync(t => t.UserId == user.Id && !t.IsConfirmed, ct);
        // Without the key ring the secret cannot be read any more: the set-up starts again.
        return totp is null || secrets.Unprotect(totp.Secret) is not { Length: > 0 } secret ? null : Describe(user, secret);
    }

    /// <summary>Confirms the enrolment with the first code. Returns the recovery codes (plain, once) or null when the code was wrong.</summary>
    public async Task<IReadOnlyList<string>?> ConfirmEnrollmentAsync(User user, string? code, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.Include(t => t.RecoveryCodes).FirstOrDefaultAsync(t => t.UserId == user.Id && !t.IsConfirmed, ct);
        if (totp is null)
        {
            return null;
        }

        var step = Totp.Verify(secrets.Unprotect(totp.Secret), code, clock.GetUtcNow(), totp.LastUsedStep);
        if (step is null)
        {
            return null;
        }

        totp.IsConfirmed = true;
        totp.LastUsedStep = step.Value;
        var codes = NewRecoveryCodes(totp);
        await db.SaveChangesAsync(ct);
        cache.InvalidateUser(user.Id);
        return codes;
    }

    /// <summary>Checks a code of the app or a recovery code. A wrong one counts against the lock-out like a wrong password.</summary>
    public async Task<bool> VerifyAsync(User user, string? input, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.Include(t => t.RecoveryCodes).FirstOrDefaultAsync(t => t.UserId == user.Id && t.IsConfirmed, ct);
        if (totp is null)
        {
            return true;
        }

        if (!await signIn.TakeAttemptAsync(user, ct))
        {
            return false;
        }

        // A code works once, also when it is sent twice at the same moment: only the request that changes the row gets in.
        var step = Totp.Verify(secrets.Unprotect(totp.Secret), input, clock.GetUtcNow(), totp.LastUsedStep);
        if (step is { } used)
        {
            if (await db.UserTotp.Where(t => t.Id == totp.Id && t.LastUsedStep < used).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedStep, used), ct) == 0)
            {
                return false;
            }

            await signIn.GiveBackAttemptAsync(user, ct);
            return true;
        }

        var hash = PasswordHasher.HashToken(NormalizeRecovery(input), RecoveryContext(user));
        var recovery = totp.RecoveryCodes.FirstOrDefault(r => r.UsedDate is null && r.CodeHash == hash);
        if (recovery is not null)
        {
            DateTime? now = clock.GetUtcNow().UtcDateTime;
            if (await db.UserRecoveryCode.Where(r => r.Id == recovery.Id && r.UsedDate == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedDate, now), ct) == 0)
            {
                return false;
            }

            await signIn.GiveBackAttemptAsync(user, ct);
            return true;
        }

        return false;
    }

    public async Task DisableAsync(User user, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.FirstOrDefaultAsync(t => t.UserId == user.Id, ct);
        if (totp is not null)
        {
            db.UserTotp.Remove(totp);
            await db.SaveChangesAsync(ct);
        }

        cache.InvalidateUser(user.Id);
    }

    public async Task<IReadOnlyList<string>> NewRecoveryCodesAsync(User user, CancellationToken ct = default)
    {
        var totp = await db.UserTotp.Include(t => t.RecoveryCodes).FirstAsync(t => t.UserId == user.Id && t.IsConfirmed, ct);
        var codes = NewRecoveryCodes(totp);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    public async Task<int> RemainingRecoveryCodesAsync(User user, CancellationToken ct = default)
        => await db.UserRecoveryCode.CountAsync(r => r.UserTotp!.UserId == user.Id && r.UsedDate == null, ct);

    private List<string> NewRecoveryCodes(UserTotp totp)
    {
        db.UserRecoveryCode.RemoveRange(totp.RecoveryCodes);
        totp.RecoveryCodes.Clear();
        var codes = new List<string>();
        for (var i = 0; i < RecoveryCodeCount; i++)
        {
            var code = PasswordHasher.RandomCode(10);
            codes.Add($"{code[..5]}-{code[5..]}");
            totp.RecoveryCodes.Add(new UserRecoveryCode { CodeHash = PasswordHasher.HashToken(code, RecoveryContext(totp.UserId)) });
        }

        return codes;
    }

    private static string NormalizeRecovery(string? input) => (input ?? string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty);

    private static string RecoveryContext(User user) => RecoveryContext(user.Id);

    private static string RecoveryContext(long userId) => "recovery:" + userId;

    private static TwoFactorEnrollment Describe(User user, string secret)
    {
        var uri = Totp.Uri(Issuer, user.Email, secret);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(new System.Drawing.Size(200, 200));
        return new TwoFactorEnrollment(secret, uri, svg);
    }
}
