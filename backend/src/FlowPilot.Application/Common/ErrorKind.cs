namespace FlowPilot.Application.Common;

/// <summary>
/// The category of an expected failure. The Api maps each kind to one HTTP status code;
/// handlers never choose status codes themselves.
/// </summary>
public enum ErrorKind
{
    /// <summary>The input broke a rule (400).</summary>
    Validation,

    /// <summary>The input clashes with existing state, such as a duplicate email (409).</summary>
    Conflict,

    /// <summary>The caller couldn't be authenticated: bad credentials or a dead session (401).</summary>
    Unauthorized,

    /// <summary>The caller is known but the request isn't allowed (403).</summary>
    Forbidden,
}
