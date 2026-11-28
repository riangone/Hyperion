using System.Text.Json;

namespace AiChatApp.Services.Infrastructure.Parsing;

public abstract class BaseCliOutputParser : ICliOutputParser
{
    public abstract bool CanHandle(string provider);

    protected static bool TryGetObjectProperty(JsonElement parent, string name, out JsonElement child)
    {
        child = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out child);
    }

    protected static bool TryGetStringProperty(JsonElement parent, string name, out string? value)
    {
        value = null;
        if (!TryGetObjectProperty(parent, name, out var child) || child.ValueKind != JsonValueKind.String) return false;
        value = child.GetString();
        return !string.IsNullOrEmpty(value);
    }

    protected static bool TryGetNumberProperty(JsonElement parent, string name, out int value)
    {
        value = 0;
        if (!TryGetObjectProperty(parent, name, out var child)) return false;
        if (child.ValueKind == JsonValueKind.Number && child.TryGetInt32(out value)) return true;
        if (child.ValueKind == JsonValueKind.String && int.TryParse(child.GetString(), out value)) return true;
        return false;
    }

    public virtual CliParseResult Parse(JsonElement root, bool isIncremental)
    {
        if (root.ValueKind == JsonValueKind.String)
        {
            var text = root.GetString();
            return new CliParseResult(text, null, null, null, null, null, !string.IsNullOrEmpty(text));
        }

        if (root.ValueKind != JsonValueKind.Object)
            return new CliParseResult(null, null, null, null, null, null, false);

        string? model = null;
        int? pt = null;
        int? ct = null;
        int? tt = null;
        string? content = null;
        bool foundSomething = false;

        // 1. Model Parsing
        if (TryGetStringProperty(root, "model", out var modelValue) || TryGetStringProperty(root, "modelVersion", out modelValue))
        {
            model = modelValue;
            foundSomething = true;
        }

        if (TryGetStringProperty(root, "type", out var typeValue) && typeValue == "session.tools_updated")
        {
            if (TryGetObjectProperty(root, "data", out var d) && TryGetStringProperty(d, "model", out var dataModel))
            {
                model = dataModel;
                foundSomething = true;
            }
        }

        // 2. Tokens Usage Parsing
        if (TryGetObjectProperty(root, "modelUsage", out var muEl))
        {
            foundSomething = true;
            int localPt = 0;
            int localCt = 0;
            int localTt = 0;
            foreach (var prop in muEl.EnumerateObject())
            {
                if (TryGetNumberProperty(prop.Value, "input_tokens", out var mit) || TryGetNumberProperty(prop.Value, "inputTokens", out mit)) { localPt = mit; }
                if (TryGetNumberProperty(prop.Value, "output_tokens", out var mot) || TryGetNumberProperty(prop.Value, "outputTokens", out mot)) { localCt = mot; }
                if (TryGetNumberProperty(prop.Value, "total_tokens", out var mtt)) { localTt = mtt; }
                if (TryGetNumberProperty(prop.Value, "cacheReadInputTokens", out var crit)) { localPt += crit; }
                if (TryGetNumberProperty(prop.Value, "cacheCreationInputTokens", out var ccit)) { localPt += ccit; }
            }
            pt = localPt;
            ct = localCt;
            if (localTt > 0) tt = localTt;
        }

        JsonElement usageProp;
        bool hasUsage = TryGetObjectProperty(root, "usage", out usageProp) ||
                        TryGetObjectProperty(root, "usage_metadata", out usageProp) ||
                        TryGetObjectProperty(root, "usageMetadata", out usageProp) ||
                        TryGetObjectProperty(root, "tokens", out usageProp);

        if (!hasUsage && TryGetObjectProperty(root, "part", out var partEl) && TryGetObjectProperty(partEl, "tokens", out usageProp))
            hasUsage = true;

        if (!hasUsage && TryGetObjectProperty(root, "message", out var msg) && TryGetObjectProperty(msg, "usage", out usageProp))
            hasUsage = true;

        if (!hasUsage && TryGetObjectProperty(root, "data", out var dataEl) && TryGetNumberProperty(dataEl, "outputTokens", out var otProp))
        {
            ct = otProp;
            foundSomething = true;
        }

        if (!hasUsage && TryGetObjectProperty(root, "stats", out var sEl) && TryGetObjectProperty(sEl, "models", out var modelsEl))
        {
            int localPt = 0;
            int localCt = 0;
            int localTt = 0;
            foreach (var m in modelsEl.EnumerateObject())
            {
                if (m.Value.ValueKind == JsonValueKind.Object && m.Value.TryGetProperty("tokens", out var modelTokens))
                {
                    foundSomething = true;
                    if (TryGetNumberProperty(modelTokens, "prompt", out var p) || TryGetNumberProperty(modelTokens, "input", out p)) localPt += p;
                    if (TryGetNumberProperty(modelTokens, "candidates", out var c) || TryGetNumberProperty(modelTokens, "output", out c)) localCt += c;
                    if (TryGetNumberProperty(modelTokens, "total", out var t)) localTt += t;
                }
            }
            pt = localPt;
            ct = localCt;
            if (localTt > 0) tt = localTt;
        }

        if (hasUsage)
        {
            foundSomething = true;
            if (TryGetNumberProperty(usageProp, "input_tokens", out var it) || TryGetNumberProperty(usageProp, "prompt_tokens", out it) || TryGetNumberProperty(usageProp, "prompt_token_count", out it) || TryGetNumberProperty(usageProp, "promptTokenCount", out it) || TryGetNumberProperty(usageProp, "inputTokenCount", out it) || TryGetNumberProperty(usageProp, "input", out it))
            { pt = it; }

            if (TryGetNumberProperty(usageProp, "output_tokens", out var ot) || TryGetNumberProperty(usageProp, "completion_tokens", out ot) || TryGetNumberProperty(usageProp, "completion_token_count", out ot) || TryGetNumberProperty(usageProp, "candidate_token_count", out ot) || TryGetNumberProperty(usageProp, "candidatesTokenCount", out ot) || TryGetNumberProperty(usageProp, "candidateTokenCount", out ot) || TryGetNumberProperty(usageProp, "outputTokenCount", out ot) || TryGetNumberProperty(usageProp, "output", out ot))
            { ct = ot; }

            if (TryGetNumberProperty(usageProp, "total_tokens", out var tot) || TryGetNumberProperty(usageProp, "total_token_count", out tot) || TryGetNumberProperty(usageProp, "totalTokenCount", out tot) || TryGetNumberProperty(usageProp, "total", out tot))
            { tt = tot; }

            if (TryGetNumberProperty(usageProp, "cache_read_input_tokens", out var crit2)) { pt = (pt ?? 0) + crit2; }
            if (TryGetNumberProperty(usageProp, "cache_creation_input_tokens", out var ccit2)) { pt = (pt ?? 0) + ccit2; }
        }

        if (TryGetObjectProperty(root, "stats", out var statsEl))
        {
            foundSomething = true;
            if (TryGetNumberProperty(statsEl, "input_tokens", out var sit)) { pt = sit; }
            if (TryGetNumberProperty(statsEl, "output_tokens", out var sot)) { ct = sot; }
            if (TryGetNumberProperty(statsEl, "total_tokens", out var stt)) { tt = stt; }
        }

        // 3. Error Handling
        string? error = null;
        if (TryGetStringProperty(root, "error", out var errText))
        {
            error = errText;
            content = $"[Error: {errText}]";
            foundSomething = true;
        }
        else if (TryGetObjectProperty(root, "error", out var errProp))
        {
            var errMsg = errProp.ValueKind == JsonValueKind.String ? errProp.GetString() :
                         TryGetStringProperty(errProp, "message", out var message) ? message : errProp.ToString();
            if (!string.IsNullOrEmpty(errMsg))
            {
                error = errMsg;
                content = $"[Error: {errMsg}]";
                foundSomething = true;
            }
        }

        return new CliParseResult(content, model, pt, ct, tt, error, foundSomething);
    }
}
