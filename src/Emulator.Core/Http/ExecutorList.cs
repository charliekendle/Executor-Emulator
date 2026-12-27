using System.Text.Json;

namespace Emulator.Core.Http;

/// <summary>
/// The executors ScriptBlox publishes, for the <c>identifyexecutor()</c> setting.
/// </summary>
/// <remarks>
/// Goes through <see cref="HttpInterceptor"/>, which neither prompts for the request, since
/// opening the dropdown is what asks for it, nor shows it. The window shows a failure under
/// the dropdown instead.
/// </remarks>
public sealed class ExecutorList(HttpInterceptor http, string url = ExecutorList.DefaultUrl)
{
    public const string DefaultUrl = "https://scriptblox.com/api/executor/list";

    /// <param name="Version">Empty if ScriptBlox gives none.</param>
    public sealed record Executor(string Name, string Version);

    /// <param name="Error">Why there are no executors, or null when there are.</param>
    public sealed record FetchResult(IReadOnlyList<Executor> Executors, string? Error);

    public async Task<FetchResult> FetchAsync(CancellationToken cancellationToken = default)
    {
        HttpExchange exchange = await http.SendAsync(
            HttpApiSource.Emulator, "GET", url, null, null, cancellationToken);

        if (exchange.State != HttpExchangeState.Completed)
            return new FetchResult([], exchange.Error);

        if (!exchange.IsSuccessStatus)
            return new FetchResult([], $"ScriptBlox returned HTTP {exchange.StatusCode}");

        IReadOnlyList<Executor> executors = Read(exchange.ResponseBody);

        return new FetchResult(executors, executors.Count == 0 ? "ScriptBlox's response held no executor names" : null);
    }

    /// <summary>
    /// Reads the executors out of a response, sorted by name and without repeats. Empty if it is not an
    /// array of executors.
    /// </summary>
    /// <remarks>
    /// The list has one entry per platform, so an executor on both Android and iOS is in it
    /// twice, with a version each. The first one listed is kept.
    /// </remarks>
    public static IReadOnlyList<Executor> Read(byte[] response)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(response);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var executors = new SortedDictionary<string, Executor>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement executor in document.RootElement.EnumerateArray())
            {
                if (executor.ValueKind == JsonValueKind.Object &&
                    executor.TryGetProperty("name", out JsonElement name) &&
                    name.ValueKind == JsonValueKind.String &&
                    name.GetString()!.Trim() is { Length: > 0 } text)
                {
                    string version =
                        executor.TryGetProperty("version", out JsonElement element) &&
                        element.ValueKind == JsonValueKind.String
                            ? element.GetString()!.Trim()
                            : "";

                    executors.TryAdd(text, new Executor(text, version));
                }
            }

            return [.. executors.Values];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// What the dropdown offers: the emulator's own name, then <paramref name="current"/> if
    /// nothing else covers it, then the fetched names.
    /// </summary>
    /// <remarks>
    /// The current name is always there, so a name saved earlier survives the list being
    /// unavailable, or the executor being dropped from it.
    /// </remarks>
    public static IReadOnlyList<string> Choices(string current, IReadOnlyList<Executor> fetched)
    {
        List<string> names = [.. fetched.Select(executor => executor.Name)];
        List<string> choices = [EmulatorSettings.DefaultExecutorName];

        if (current != EmulatorSettings.DefaultExecutorName && !names.Contains(current))
            choices.Add(current);

        choices.AddRange(names.Where(name => name != EmulatorSettings.DefaultExecutorName));
        return choices;
    }

    /// <summary>
    /// The version to report beside <paramref name="name"/>: its own if ScriptBlox gives one,
    /// otherwise the emulator's.
    /// </summary>
    public static string VersionOf(string name, IReadOnlyList<Executor> fetched)
    {
        string? version = name == EmulatorSettings.DefaultExecutorName
            ? null
            : fetched.FirstOrDefault(executor => executor.Name == name)?.Version;

        return string.IsNullOrEmpty(version) ? BuildInfo.Version : version;
    }
}
