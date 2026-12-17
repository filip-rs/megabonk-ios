using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// Maps each internal call name the generated code resolves ("Ns.Type::Method(ParamTypes)") to the C function type
/// IL2CPP calls it with, from the metadata of the matching internal-call method.
/// </summary>
internal static class IcallThunks
{
    public sealed record Result(IReadOnlyList<(string Name, string Signature)> Thunks, IReadOnlyList<(string Name, string Problem)> Problems);

    public static Result Build(IEnumerable<string> icallNames, Il2CppMetadata meta, RuntimeTypes types)
    {
        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < meta.Methods.Length; i++)
        {
            if (!meta.Methods[i].IsInternalCall) continue;
            var key = meta.MethodFullName(i);
            if (!byName.TryGetValue(key, out var l)) byName[key] = l = [];
            l.Add(i);
        }

        var thunks = new List<(string, string)>();
        var problems = new List<(string, string)>();
        foreach (var icall in icallNames.Distinct().Order(StringComparer.Ordinal))
        {
            int open = icall.IndexOf('(');
            string key = open < 0 ? icall : icall[..open];
            var ps = open < 0 ? null : SplitParams(icall[(open + 1)..^1]);
            if (!byName.TryGetValue(key, out var candidates)) { problems.Add((icall, "no internal-call method with this name")); continue; }
            var matching = candidates.Where(m => ps is null || meta.Methods[m].ParameterCount == ps.Count).ToList();
            if (matching.Count > 1 && ps is not null)
                matching = matching.Where(m => types.ParameterNames(m).SequenceEqual(ps)).ToList();
            if (matching.Count != 1) { problems.Add((icall, $"{matching.Count} matching methods")); continue; }
            var sig = types.CFunctionType(matching[0], out var problem);
            if (sig is null) problems.Add((icall, problem ?? "?"));
            else thunks.Add((icall, sig));
        }
        return new Result(thunks, problems);
    }

    private static List<string> SplitParams(string s)
    {
        var result = new List<string>();
        if (s.Length == 0) return result;
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '<') depth++;
            else if (s[i] == '>') depth--;
            else if (s[i] == ',' && depth == 0) { result.Add(s[start..i]); start = i + 1; }
        }
        result.Add(s[start..]);
        return result;
    }
}
