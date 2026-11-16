using System.Text.Json.Nodes;

namespace Starfin.Dvd;

/// <summary>Partition refinement of a completed deterministic menu graph.
/// Equal artwork alone is insufficient: every observable button effect and every
/// successor equivalence class must agree. Focus remains on incoming edges.</summary>
internal static class MenuStateReducer
{
    public static (JsonObject Screens, string InitialScreen) Reduce(JsonObject screens, string initial, CancellationToken token)
    {
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(); pending.Push(initial);
        while (pending.TryPop(out var key))
        {
            token.ThrowIfCancellationRequested();
            if (!reachable.Add(key)) continue;
            foreach (var button in screens[key]!["buttons"]!.AsObject())
                if (button.Value?["screen"] is JsonNode target) pending.Push(target.GetValue<string>());
        }
        string[] keys = screens.Select(s => s.Key).Where(reachable.Contains).ToArray();
        var classes = keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var signatures = new Dictionary<string, int>(StringComparer.Ordinal);
            var next = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                var copy = screens[key]!.DeepClone();
                // Diagnostic names do not affect rendering or execution. All media,
                // geometry references, button effects, focus and action fields do.
                copy.AsObject().Remove("name");
                foreach (var button in copy["buttons"]!.AsObject())
                    if (button.Value?["screen"] is JsonNode target)
                        button.Value["screen"] = classes[target.GetValue<string>()];
                string signature = classes[key] + ":" + copy.ToJsonString();
                if (!signatures.TryGetValue(signature, out int group))
                    signatures[signature] = group = signatures.Count;
                next[key] = group;
            }
            bool stable = keys.All(k => next[k] == classes[k]);
            classes = next;
            if (stable) break;
        }
        var representatives = keys.GroupBy(k => classes[k]).ToDictionary(g => g.Key, g => g.First());
        var result = new JsonObject();
        foreach (string key in representatives.Values)
        {
            var copy = screens[key]!.DeepClone();
            foreach (var button in copy["buttons"]!.AsObject())
                if (button.Value?["screen"] is JsonNode target)
                    button.Value["screen"] = representatives[classes[target.GetValue<string>()]];
            result[key] = copy;
        }
        return (result, representatives[classes[initial]]);
    }
}
