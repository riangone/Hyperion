namespace AiChatApp.Services.Infrastructure;

public record ModelCapabilities(bool Streaming = true, bool Thinking = false);

public static class ProviderRegistry
{
    public static ModelCapabilities GetCapabilities(string provider, string? model = null)
    {
        var norm = NormalizeProvider(provider, model);
        if (norm.Equals("DeepSeek", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("Dsh", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelCapabilities(Streaming: true, Thinking: true);
        }
        if (norm.Equals("OpenCode", StringComparison.OrdinalIgnoreCase))
        {
            var m = model?.ToLowerInvariant() ?? "";
            bool thinking = m.Contains("deepseek") || m.Contains("mimo") || m.Contains("glm") ||
                            m.Contains("beam") || m.Contains("flint") || m.Contains("nemotron") ||
                            m.Contains("pickle") || m.Contains("muse");
            return new ModelCapabilities(Streaming: true, Thinking: thinking);
        }
        return new ModelCapabilities(Streaming: true, Thinking: false);
    }

    public static IReadOnlyList<(string Value, string Label, string[] Variants, bool Thinking)> GetDshKnownModels() => new[]
    {
        ("deepseek-flash", "DeepSeek V4.1 Flash (DSH Official)", new[] { "low", "high", "max" }, true),
        ("deepseek-v4-pro", "DeepSeek V4 Pro (DSH Official)", new[] { "low", "high", "max" }, true)
    };

    public static IReadOnlyList<(string Value, string Label, string[] Variants, bool Thinking)> GetOpenCodeKnownModels() => new[]
    {
        ("opencode/deepseek-v4.1-flash-free", "DeepSeek V4.1 Flash (Free)", new[] { "low", "medium", "high", "max" }, true),
        ("opencode/mimo-v2.6-flash-free", "MiMo v2.6 Flash (Free)", new[] { "low", "medium", "high" }, true),
        ("opencode/glm-5.3-flash-free", "GLM 5.3 Flash (Free)", new[] { "low", "medium", "high" }, true),
        ("opencode/beam-free", "Beam (Free)", new[] { "low", "medium" }, true),
        ("opencode/flint-40b-free", "Flint 40B (Free)", new[] { "low", "medium", "high" }, true),
        ("opencode/nemotron-3.5-lightning-free", "Nemotron 3.5 Lightning (Free)", new[] { "low", "medium", "high" }, true),
        ("opencode/nemotron-3.5-super-vl-free", "Nemotron 3.5 Super VL (Free)", new[] { "low", "medium", "high" }, true),
        ("opencode/big-pickle", "Big Pickle", Array.Empty<string>(), true),
        ("opencode/muse-spark-1.3-contributor-free", "Muse Spark 1.3 Contributor (Free)", new[] { "low", "medium", "high", "max" }, true),
        ("deepseek/deepseek-flash", "DeepSeek V4.1 Flash (Official)", new[] { "low", "high", "max" }, true),
        ("deepseek/deepseek-v4-pro", "DeepSeek V4 Pro (Official)", new[] { "low", "high", "max" }, true)
    };

    public static IReadOnlyList<(string Value, string Label, string[] Variants, bool Thinking)> GetClaudeKnownModels() => new[]
    {
        ("sonnet", "Claude Sonnet (Auto / Recommended)", new[] { "low", "medium", "high", "max" }, false),
        ("opus", "Claude Opus (Auto)", new[] { "low", "medium", "high", "max" }, false),
        ("haiku", "Claude Haiku (Auto)", new[] { "low", "medium", "high", "max" }, false),
        ("claude-sonnet-5-5", "Claude Sonnet 5.5", new[] { "low", "medium", "high", "max" }, false),
        ("claude-opus-5-5", "Claude Opus 5.5", new[] { "low", "medium", "high", "max" }, false),
        ("claude-haiku-5-5", "Claude Haiku 5.5", new[] { "low", "medium", "high", "max" }, false),
        ("claude-sonnet-4-6", "Claude Sonnet 4.6 (Legacy)", Array.Empty<string>(), false),
        ("claude-opus-4-8", "Claude Opus 4.8 (Legacy)", Array.Empty<string>(), false),
        ("claude-haiku-4-5-20251001", "Claude Haiku 4.5 (Legacy)", Array.Empty<string>(), false)
    };
    /// <summary>
    /// Subscription-based CLI and local providers that do not have artificial in-app token limits.
    /// External CLI tools manage their own subscriptions and quotas.
    /// </summary>
    public static readonly HashSet<string> SubscriptionProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Antigravity", "Gemini", "Claude", "Codex", "Copilot", "OpenCode", "Dsh", "LmStudio", "LlamaCpp"
    };

    public static bool IsSubscriptionProvider(string? provider) =>
        !string.IsNullOrEmpty(provider) && SubscriptionProviders.Contains(provider);

    /// <summary>
    /// Effective token quota. If explicitly configured under AiSettings:Quotas:<Provider>, that value is respected.
    /// For subscription-based CLI and local models without explicit override, returns null (no in-app token limit).
    /// For non-subscription providers without explicit override, returns default quota.
    /// </summary>
    public static long? GetEffectiveQuota(Microsoft.Extensions.Configuration.IConfiguration? config, string normalizedProvider)
    {
        var configured = config?.GetValue<long?>($"AiSettings:Quotas:{normalizedProvider}");
        if (configured is > 0) return configured.Value;
        if (IsSubscriptionProvider(normalizedProvider)) return null;
        return Quotas.TryGetValue(normalizedProvider, out var q) ? q : 1_000_000L;
    }

    /// <summary>Token quota per stats window: AiSettings:Quotas:<Provider> overrides the built-in default.</summary>
    public static long GetQuota(Microsoft.Extensions.Configuration.IConfiguration? config, string normalizedProvider)
    {
        var configured = config?.GetValue<long?>($"AiSettings:Quotas:{normalizedProvider}");
        if (configured is > 0) return configured.Value;
        return Quotas.TryGetValue(normalizedProvider, out var q) ? q : 1_000_000L;
    }

    public static string NormalizeProvider(string? provider, string? model = null)
    {
        var p = (provider ?? "").ToLower();
        var m = model?.ToLower() ?? "";
        
        if (p.Contains("copilot")) return "Copilot";
        if (p.Contains("antigravity") || p.Contains("gemini") || m.Contains("antigravity") || m.Contains("gemini")) return "Antigravity";
        if (p.Contains("claude") || p.Contains("anthropic") || m.Contains("claude") || m.Contains("anthropic") || m.Contains("sonnet") || m.Contains("haiku") || m.Contains("opus")) return "Claude";
        if (p.Contains("codex") || m.Contains("codex")) return "Codex";
        if (p.Contains("dsh")) return "Dsh";
        if (p.Contains("opencode") || p.Contains("open-code") || m.Contains("opencode") || m.Contains("open-code")) return "OpenCode";
        if (p.Contains("deepseek") || m.Contains("deepseek")) return "DeepSeek";
        if (p.Contains("gh-copilot") || m.Contains("gpt-4") && p == "copilot") return "Copilot";
        if (p.Contains("gpt") || p.Contains("openai") || m.Contains("gpt-") || m.Contains("o1-") || m.Contains("o3-")) return "OpenAI";
        if (p.Contains("lmstudio") || p.Contains("lm-studio") || m.Contains("lmstudio")) return "LmStudio";
        if (p.Contains("llamacpp") || p.Contains("llama.cpp") || p.Contains("llama-cpp") || m.Contains("llamacpp")) return "LlamaCpp";

        return "Other";
    }

    public static string GetColorClass(string provider)
    {
        return provider switch {
            "Antigravity" or "Gemini" => "text-blue-400",
            "Claude" => "text-orange-400",
            "Codex" => "text-emerald-400",
            "Copilot" => "text-indigo-400",
            "OpenCode" => "text-yellow-400",
            "Dsh" => "text-teal-400",
            "OpenAI" => "text-emerald-500",
            "DeepSeek" => "text-cyan-400",
            "LmStudio" => "text-pink-400",
            "LlamaCpp" => "text-lime-400",
            _ => "text-primary"
        };
    }

    public static readonly string[] AllProviders = { "Antigravity", "Claude", "Codex", "Copilot", "OpenCode", "Dsh", "OpenAI", "DeepSeek", "LmStudio", "LlamaCpp" };

    public static readonly Dictionary<string, long> Quotas = new() {
        { "Antigravity", 10000000 },
        { "Gemini", 10000000 },
        { "Claude", 5000000 },
        { "Codex", 2000000 },
        { "Copilot", 2000000 },
        { "OpenCode", 5000000 },
        { "Dsh", 20000000 },
        { "OpenAI", 2000000 },
        { "DeepSeek", 20000000 },
        { "LmStudio", 100000000 },
        { "LlamaCpp", 100000000 },
        { "Other", 1000000 }
    };
}
