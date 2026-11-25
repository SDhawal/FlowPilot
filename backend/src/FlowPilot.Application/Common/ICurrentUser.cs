namespace FlowPilot.Application.Common;

/// <summary>
/// The signed-in caller of the current request. Implemented in the Api from the validated
/// access token, so Application code never touches HTTP.
/// </summary>
public interface ICurrentUser
{
    /// <summary>The user's id (<c>sub</c>), or <c>null</c> for an anonymous request.</summary>
    Guid? UserId { get; }

    /// <summary>
    /// The user's id. Throws when the request is anonymous: an endpoint that forgot its
    /// authorization requirement fails with a 500 instead of ever reading someone else's data.
    /// </summary>
    Guid RequiredUserId { get; }

    /// <summary>The session (refresh-token family) the access token belongs to (<c>sid</c>), or <c>null</c> when anonymous.</summary>
    Guid? SessionId { get; }
}
