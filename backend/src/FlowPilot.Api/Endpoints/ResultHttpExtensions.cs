using FlowPilot.Application.Common;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace FlowPilot.Api.Endpoints;

/// <summary>Turns an Application <see cref="Error"/> into RFC 7807 problem details. The only place that picks status codes.</summary>
public static class ResultHttpExtensions
{
    public static ProblemHttpResult ToProblem(this Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var status = error.Kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => throw new InvalidOperationException($"Unmapped error kind {error.Kind}."),
        };

        // HttpValidationProblemDetails carries "errors" in the standard shape; without field errors it's plain.
        var problem = error.FieldErrors.Count > 0
            ? new HttpValidationProblemDetails(error.FieldErrors.ToDictionary())
            : new ProblemDetails();
        problem.Status = status;
        problem.Title = error.Title;
        problem.Detail = error.Detail;

        return TypedResults.Problem(problem);
    }
}
