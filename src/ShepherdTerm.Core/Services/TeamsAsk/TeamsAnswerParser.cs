using System.Text.Json;

namespace ShepherdTerm.Core.Services;

/// <summary>One card submission, as saved by the flow.</summary>
/// <param name="Pane">
/// "Message an agent" card: the chosen dropdown value (<c>data.pane</c>, an opaque per-card token),
/// else null. Other cards ignore it.
/// </param>
public sealed record TeamsAnswer(
    string QuestionId,
    string Action,
    string? Text,
    string? ResponderUpn,
    string? ResponderName,
    string? Pane = null);

/// <summary>
/// Parses the answer file the flow writes. "File content = Body of Post adaptive card and wait for
/// a response" gives <c>{ "data": { questionId, action, answer }, "responder": { userPrincipalName, … } }</c>;
/// some exports wrap that in <c>{ "body": … }</c>, and a hand-built flow may write the flat
/// <c>{ questionId, action, answer }</c>. All three are accepted; property names are case-insensitive.
/// The flow merges every card input into <c>data</c>: <c>answer</c> (text box) and, on the "Message
/// an agent" card, <c>pane</c> (dropdown). Unknown fields are ignored.
/// </summary>
public static class TeamsAnswerParser
{
    public static bool TryParse(string? json, out TeamsAnswer answer, out string error)
    {
        answer = null!;
        error = "";
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json ?? "", new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException)
        {
            error = "not valid JSON";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "not a JSON object";
                return false;
            }

            JsonElement container = root;
            if (Get(root, "body") is { ValueKind: JsonValueKind.Object } body && Get(root, "data") == null && Get(root, "questionId") == null)
                container = body;

            JsonElement? data = Get(container, "data");
            JsonDocument? nested = null;
            try
            {
                // Some connectors hand over "data" as a JSON string.
                if (data is { ValueKind: JsonValueKind.String } s)
                {
                    try
                    {
                        nested = JsonDocument.Parse(s.GetString() ?? "");
                        data = nested.RootElement;
                    }
                    catch (JsonException)
                    {
                        data = null;
                    }
                }
                if (data is not { ValueKind: JsonValueKind.Object })
                    data = Get(container, "questionId") != null ? container : null;
                if (data == null)
                {
                    error = "no card data (expected data.questionId)";
                    return false;
                }

                var questionId = String(data.Value, "questionId");
                if (string.IsNullOrWhiteSpace(questionId))
                {
                    error = "no questionId";
                    return false;
                }
                var action = String(data.Value, "action");
                if (string.IsNullOrWhiteSpace(action))
                {
                    error = "no action";
                    return false;
                }

                var responder = Get(container, "responder") ?? Get(root, "responder");
                string? upn = null, name = null;
                if (responder is { ValueKind: JsonValueKind.Object } r)
                {
                    upn = String(r, "userPrincipalName") ?? String(r, "email");
                    name = String(r, "displayName");
                }

                answer = new TeamsAnswer(questionId.Trim(), action.Trim(), String(data.Value, "answer"), Blank(upn), Blank(name),
                    Blank(String(data.Value, "pane")));
                return true;
            }
            finally
            {
                nested?.Dispose();
            }
        }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static JsonElement? Get(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value.ValueKind == JsonValueKind.Null ? null : p.Value;
        }
        return null;
    }

    private static string? String(JsonElement obj, string name) =>
        Get(obj, name) is { } v
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? v.GetRawText() : null
            : null;
}
