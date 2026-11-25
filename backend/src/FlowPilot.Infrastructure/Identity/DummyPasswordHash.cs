using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>
/// A hash of a random password nobody knows, made once per process. Sign-in verifies against it when the
/// email is unknown or the account is locked, so those cases cost one password hash, just like a real
/// wrong password, and response time doesn't reveal which emails have accounts.
/// </summary>
/// <remarks>
/// A singleton with its own <see cref="PasswordHasher{TUser}"/> (Identity registers the hasher as scoped,
/// and a singleton must not capture a scoped service). Same options, so the same work factor.
/// </remarks>
public sealed class DummyPasswordHash
{
    private readonly PasswordHasher<ApplicationUser> _hasher;
    private readonly string _hash;
    private readonly ApplicationUser _user = new();

    public DummyPasswordHash(IOptions<PasswordHasherOptions> options)
    {
        _hasher = new PasswordHasher<ApplicationUser>(options);
        _hash = _hasher.HashPassword(_user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    }

    /// <summary>Spends the same work as checking a real password. The result is always a failure.</summary>
    public void Verify(string password) => _hasher.VerifyHashedPassword(_user, _hash, password);
}
