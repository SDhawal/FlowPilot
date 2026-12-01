using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;

namespace FlowPilot.UnitTests.Auth;

/// <summary>In-memory <see cref="IRefreshTokenStore"/> for handler tests. Mirrors the real store's semantics.</summary>
internal sealed class FakeRefreshTokenStore : IRefreshTokenStore
{
    public List<NewRefreshToken> Added { get; } = [];

    public Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        work(cancellationToken);

    public Task<StoredRefreshToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> TryRotateAsync(Guid tokenId, Guid successorId, DateTimeOffset now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task AddAsync(NewRefreshToken token, CancellationToken cancellationToken)
    {
        Added.Add(token);
        return Task.CompletedTask;
    }

    public Task<bool> FamilyHasActiveTokenAsync(Guid familyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<int> RevokeFamilyAsync(Guid familyId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<int> RevokeAllForUserAsync(Guid userId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>Issues recognisable fake access tokens: "access:{user}:{session}:{stamp}".</summary>
internal sealed class FakeAccessTokenIssuer(TimeProvider timeProvider) : IAccessTokenIssuer
{
    public AccessToken Issue(Guid userId, Guid sessionId, string securityStamp) =>
        new($"access:{userId}:{sessionId}:{securityStamp}", timeProvider.GetUtcNow().AddMinutes(15), 900);
}

/// <summary>Scriptable <see cref="IIdentityService"/>.</summary>
internal sealed class FakeIdentityService : IIdentityService
{
    public Result<AuthUser>? CreateResult { get; set; }

    public IReadOnlyList<string> PasswordPolicyErrors { get; set; } = [];

    public int CreateCalls { get; private set; }

    public int PolicyCalls { get; private set; }

    public Task<Result<AuthUser>> CreateUserAsync(string email, string password, CancellationToken cancellationToken)
    {
        CreateCalls++;
        return Task.FromResult(CreateResult ?? throw new InvalidOperationException("CreateResult not set."));
    }

    public Task<IReadOnlyList<string>> ValidatePasswordAsync(string email, string password, CancellationToken cancellationToken)
    {
        PolicyCalls++;
        return Task.FromResult(PasswordPolicyErrors);
    }

    public Task<AuthUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<UserSummary?> FindByIdAsync(Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> RotateSecurityStampAsync(Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
