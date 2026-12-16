using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using Npgsql;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>Builds tool results: JSON text for the model, plus the same JSON as structured content.</summary>
public static class ToolResults
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),

        // Results are read by language models, not embedded in HTML: keep "č" and quotes as they are
        // instead of \u010D escapes, which cost tokens and readability.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static CallToolResult Ok(object value)
    {
        var element = JsonSerializer.SerializeToElement(value, Json);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = element.GetRawText() }],
            StructuredContent = element,
            IsError = false,
        };
    }

    public static CallToolResult Error(string code, string message, bool retryable, object? details = null)
    {
        var element = JsonSerializer.SerializeToElement(new { error = new { code, message, retryable, details } }, Json);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = element.GetRawText() }],
            StructuredContent = element,
            IsError = true,
        };
    }

    /// <summary>
    /// Runs a tool body and turns expected failures into error results the agent can act on.
    /// Database constraint violations are reported as validation errors: the database is the final
    /// authority on what is valid, so the sandbox does not duplicate every rule in C#.
    /// </summary>
    public static async Task<CallToolResult> Run(Func<Task<object>> body)
    {
        try
        {
            return Ok(await body());
        }
        catch (ToolException e)
        {
            return Error(e.Code, e.Message, e.Retryable, e.Details);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.NotNullViolation or PostgresErrorCodes.UniqueViolation)
        {
            return Error("validation_failed", $"The data was rejected by the ERP: {e.MessageText}", retryable: false, new { constraint = e.ConstraintName });
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.CharacterNotInRepertoire or PostgresErrorCodes.UntranslatableCharacter or PostgresErrorCodes.InvalidTextRepresentation)
        {
            // For example a NUL character in text or JSON: bad input from the agent, not a sandbox failure.
            return Error("validation_failed", "The input contains characters or values the ERP cannot store.", retryable: false);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable)
        {
            return Error("conflict", "The record is being changed by another operation. Try again.", retryable: true);
        }
        catch (NpgsqlException e) when (e.InnerException is TimeoutException || (e is PostgresException p && p.SqlState == PostgresErrorCodes.QueryCanceled))
        {
            return Error("timeout", "The ERP did not answer in time.", retryable: true);
        }
    }
}
