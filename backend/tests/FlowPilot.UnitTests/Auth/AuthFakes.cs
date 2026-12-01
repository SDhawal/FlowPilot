using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;

namespace FlowPilot.UnitTests.Auth;

/// <summary>
/// In-memory <see cref="IRefreshTokenStore"/> with the same semantics as the Postgres one (compare-and-set rotation,
/// revocation touches only active rows). The integration tests prove the real store; this lets handler tests
/// cover every branch quickly.
/// </summary>
internal sealed class FakeRefreshTokenStore : IRefreshTokenStore
{
    private readonly List<Row> _rows = [];

    /// <summary>Owners known to the store, keyed by user id (what FindByHash joins to).</summary>
    public Dictionary<Guid, AuthUser> Owners { get; } = [];

    public List<NewRefreshToken> Added { get; } = [];

    /// <summary>Set to make the next TryRotate lose, as if a concurrent request rotated first.</summary>
    public bool LoseNextRotation { get; set; }

    /// <summary>Runs at the moment the rotation is lost, to simulate something else happening meanwhile.</summary>
    public Action? WhileLosingRotation { get; set; }

    public IReadOnlyList<Row> Rows => _rows;

    public Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        work(cancellationToken);

    public Task<StoredRefreshToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        var row = _rows.SingleOrDefault(r => r.TokenHash.SequenceEqual(tokenHash));
        return Task.FromResult(row is null
            ? null
            : new StoredRefreshToken(
                row.Id, row.UserId, row.FamilyId, row.StampHash, row.ExpiresAt, row.FamilyExpiresAt,
                row.RevokedAt, row.RevokedReason, Owners.GetValueOrDefault(row.UserId)));
    }

    public Task<bool> TryRotateAsync(Guid tokenId, Guid successorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = _rows.Single(r => r.Id == tokenId);
        if (LoseNextRotation)
        {
            // Simulate the other request winning: it rotated this row a moment ago and inserted its successor.
            LoseNextRotation = false;
            var winner = new Row
            {
                Id = Guid.CreateVersion7(),
                UserId = row.UserId,
                FamilyId = row.FamilyId,
                TokenHash = Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray(),
                StampHash = row.StampHash,
                ExpiresAt = now.AddDays(14) < row.FamilyExpiresAt ? now.AddDays(14) : row.FamilyExpiresAt,
                FamilyExpiresAt = row.FamilyExpiresAt,
            };
            Revoke(row, now, RefreshTokenRevocationReason.Rotated);
            row.ReplacedById = winner.Id;
            _rows.Add(winner);
            WhileLosingRotation?.Invoke();
            return Task.FromResult(false);
        }

        if (row.RevokedAt is not null)
        {
            return Task.FromResult(false);
        }

        Revoke(row, now, RefreshTokenRevocationReason.Rotated);
        row.ReplacedById = successorId;
        return Task.FromResult(true);
    }

    public Task AddAsync(NewRefreshToken token, CancellationToken cancellationToken)
    {
        Added.Add(token);
        _rows.Add(new Row
        {
            Id = token.Id,
            UserId = token.UserId,
            FamilyId = token.FamilyId,
            TokenHash = token.TokenHash,
            StampHash = token.StampHash,
            ExpiresAt = token.ExpiresAt,
            FamilyExpiresAt = token.FamilyExpiresAt,
        });
        return Task.CompletedTask;
    }

    public Task<bool> FamilyHasActiveTokenAsync(Guid familyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.Any(r => r.FamilyId == familyId && r.RevokedAt is null && r.ExpiresAt > now));

    public Task<int> RevokeFamilyAsync(Guid familyId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromResult(RevokeWhere(r => r.FamilyId == familyId, reason, now));

    public Task<int> RevokeAllForUserAsync(Guid userId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromResult(RevokeWhere(r => r.UserId == userId, reason, now));

    public Row RowFor(Guid id) => _rows.Single(r => r.Id == id);

    private int RevokeWhere(Func<Row, bool> match, RefreshTokenRevocationReason reason, DateTimeOffset now)
    {
        var active = _rows.Where(r => match(r) && r.RevokedAt is null).ToList();
        active.ForEach(r => Revoke(r, now, reason));
        return active.Count;
    }

    private static void Revoke(Row row, DateTimeOffset now, RefreshTokenRevocationReason reason)
    {
        row.RevokedAt = now;
        row.RevokedReason = reason;
    }

    internal sealed class Row
    {
        public Guid Id { get; init; }

        public Guid UserId { get; init; }

        public Guid FamilyId { get; init; }

        public byte[] TokenHash { get; init; } = [];

        public byte[] StampHash { get; init; } = [];

        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset FamilyExpiresAt { get; init; }

        public DateTimeOffset? RevokedAt { get; set; }

        public RefreshTokenRevocationReason? RevokedReason { get; set; }

        public Guid? ReplacedById { get; set; }
    }
}

/// <summary>Records auth events so tests can assert that an alarm was (or wasn't) raised.</summary>
internal sealed class FakeAuthEventLog : IAuthEventLog
{
    public List<string> Events { get; } = [];

    public void RefreshTokenGraceReuse(Guid userId, Guid familyId) => Events.Add($"GraceReuse:{familyId}");

    public void RefreshTokenReuseDetected(Guid userId, Guid familyId) => Events.Add($"ReuseDetected:{familyId}");

    public void SessionRevoked(Guid userId, Guid? familyId, RefreshTokenRevocationReason reason) =>
        Events.Add($"SessionRevoked:{familyId}:{reason}");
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

    public AuthUser? VerifyResult { get; set; }

    public IReadOnlyList<string> PasswordPolicyErrors { get; set; } = [];

    public int CreateCalls { get; private set; }

    public int PolicyCalls { get; private set; }

    public int VerifyCalls { get; private set; }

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

    public Task<AuthUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        VerifyCalls++;
        return Task.FromResult(VerifyResult);
    }

    public Task<UserSummary?> FindByIdAsync(Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public List<Guid> RotatedStamps { get; } = [];

    public bool UserExists { get; set; } = true;

    public Task<bool> RotateSecurityStampAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (UserExists)
        {
            RotatedStamps.Add(userId);
        }

        return Task.FromResult(UserExists);
    }
}
