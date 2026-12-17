using Bonk.Elf;

namespace Bonk.Translator;

public enum MatchMethod { Exact, Propagated, Symbol, Aligned, Equivalent }

public readonly record struct RuntimeMatch(ulong TargetAddress, ulong ReferenceAddress, string Name, MatchMethod Method);

/// <summary>A binary prepared for matching: FDE-bounded functions in one section, with fingerprints.</summary>
public sealed class MatchSide
{
    public required ElfFile Elf { get; init; }
    public required SymbolMap Symbols { get; init; }
    public required Dictionary<ulong, FunctionFingerprint> Functions { get; init; }

    public static MatchSide Build(ElfFile elf, string sectionName, SymbolMap? namesFrom = null)
    {
        var symbols = new SymbolMap(elf);
        var section = elf.RequireSection(sectionName);
        // Several FDEs can share a start address (e.g. a zero-length one next to the real one): keep the largest.
        var fdes = EhFrameParser.ParseFromHeader(elf).Where(f => section.Contains(f.Start))
            .GroupBy(f => f.Start).Select(g => g.MaxBy(f => f.Size)).ToList();
        var funcs = new Dictionary<ulong, FunctionFingerprint>(fdes.Count);
        var results = new FunctionFingerprint[fdes.Count];
        Parallel.For(0, fdes.Count, i => results[i] = FunctionFingerprint.Compute(elf, namesFrom ?? symbols, fdes[i]));
        foreach (var r in results) funcs[r.Start] = r;
        return new MatchSide { Elf = elf, Symbols = namesFrom ?? symbols, Functions = funcs };
    }
}

/// <summary>
/// Names functions of a stripped binary (target) by matching them against a reference binary with symbols that
/// was built from the same runtime sources with the same toolchain.
/// </summary>
public static class RuntimeMatcher
{
    /// <param name="referenceNames">Address → name for reference functions (e.g. from a separate debug file).</param>
    /// <param name="seed">Matches found against another reference; re-anchored here by name so they can propagate.</param>
    public static Dictionary<ulong, RuntimeMatch> Match(MatchSide target, MatchSide reference, IReadOnlyDictionary<ulong, string> referenceNames,
        IReadOnlyDictionary<ulong, RuntimeMatch>? seed = null)
    {
        var matches = new Dictionary<ulong, RuntimeMatch>();
        var usedRef = new HashSet<ulong>();
        if (seed is not null)
        {
            var byName = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var (addr, name) in referenceNames) byName.TryAdd(name, addr);
            foreach (var m in seed.Values)
            {
                ulong r = byName.TryGetValue(m.Name, out var ra) ? ra : 0;
                matches[m.TargetAddress] = m with { ReferenceAddress = r };
                if (r != 0) usedRef.Add(r);
            }
        }

        // 0) Functions that still have a symbol in the target keep it (exports, C++ library code).
        foreach (var f in target.Functions.Values)
        {
            var sym = target.Symbols.FindContaining(f.Start);
            if (sym is { } s && s.Value == f.Start && s.Name.Length > 0 && !matches.ContainsKey(f.Start))
            {
                var refAddr = referenceNames.FirstOrDefault(kv => kv.Value == s.Name).Key;
                matches[f.Start] = new RuntimeMatch(f.Start, refAddr, s.Name, MatchMethod.Symbol);
                if (refAddr != 0) usedRef.Add(refAddr);
            }
        }

        // 1) Exact fingerprint matches that are unique on both sides.
        var targetByHash = target.Functions.Values.GroupBy(f => f.Hash).ToDictionary(g => g.Key, g => g.ToList());
        var refByHash = reference.Functions.Values.GroupBy(f => f.Hash).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (hash, tlist) in targetByHash)
        {
            if (tlist.Count != 1 || !refByHash.TryGetValue(hash, out var rlist) || rlist.Count != 1) continue;
            var t = tlist[0];
            var r = rlist[0];
            if (matches.ContainsKey(t.Start) || usedRef.Contains(r.Start)) continue;
            if (!referenceNames.TryGetValue(r.Start, out var name)) continue;
            matches[t.Start] = new RuntimeMatch(t.Start, r.Start, name, MatchMethod.Exact);
            usedRef.Add(r.Start);
        }

        // 2) Iterate to a fixpoint:
        //    a) context matching: fingerprint + names of already-identified callees (disambiguates small wrappers
        //       and thunks that compile to identical bytes but forward to different runtime functions);
        //    b) call-graph propagation: if T matches R and both make the same number of outgoing calls, the k-th
        //       callee of T corresponds to the k-th callee of R when their fingerprints agree.
        bool changed = true;
        int rounds = 0;
        while (changed && rounds++ < 50)
        {
            changed = ContextRound(target, reference, referenceNames, matches, usedRef);
            changed |= AlignGaps(target, reference, referenceNames, matches, usedRef);
            foreach (var m in matches.Values.ToList())
            {
                if (m.ReferenceAddress == 0) continue;
                if (!target.Functions.TryGetValue(m.TargetAddress, out var tf) || !reference.Functions.TryGetValue(m.ReferenceAddress, out var rf))
                    continue;
                if (tf.OutgoingCalls.Length != rf.OutgoingCalls.Length) continue;
                for (int k = 0; k < tf.OutgoingCalls.Length; k++)
                {
                    ulong tc = tf.OutgoingCalls[k], rc = rf.OutgoingCalls[k];
                    if (matches.ContainsKey(tc) || usedRef.Contains(rc)) continue;
                    if (!target.Functions.TryGetValue(tc, out var tcf) || !reference.Functions.TryGetValue(rc, out var rcf)) continue;
                    if (tcf.Hash != rcf.Hash && tcf.ShapeHash != rcf.ShapeHash) continue;
                    if (!referenceNames.TryGetValue(rc, out var name)) continue;
                    matches[tc] = new RuntimeMatch(tc, rc, name, MatchMethod.Propagated);
                    usedRef.Add(rc);
                    changed = true;
                }
            }
        }
        EquivalenceRound(target, reference, referenceNames, matches);
        return matches;
    }

    /// <summary>
    /// The linker keeps each object file's functions in order. Between two matched neighbours T1→R1 and T2→R2
    /// (R1 &lt; R2, close together), unmatched target functions correspond in order to the reference functions
    /// between R1 and R2; the reference may contain extra functions the game's link dropped. Align with an LCS
    /// over fingerprints.
    /// </summary>
    private static bool AlignGaps(MatchSide target, MatchSide reference, IReadOnlyDictionary<ulong, string> referenceNames,
        Dictionary<ulong, RuntimeMatch> matches, HashSet<ulong> usedRef)
    {
        const int MaxGap = 96;
        var tSorted = target.Functions.Keys.OrderBy(a => a).ToArray();
        var rSorted = reference.Functions.Keys.OrderBy(a => a).ToArray();
        var rIndex = new Dictionary<ulong, int>(rSorted.Length);
        for (int i = 0; i < rSorted.Length; i++) rIndex[rSorted[i]] = i;

        bool changed = false;
        int prev = -1;
        for (int i = 0; i < tSorted.Length; i++)
        {
            if (!matches.TryGetValue(tSorted[i], out var m) || m.ReferenceAddress == 0 || !rIndex.ContainsKey(m.ReferenceAddress))
                continue;
            if (prev >= 0 && i - prev > 1 && i - prev <= MaxGap)
            {
                int r1 = rIndex[matches[tSorted[prev]].ReferenceAddress], r2 = rIndex[m.ReferenceAddress];
                if (r2 > r1 + 1 && r2 - r1 <= MaxGap * 2)
                {
                    var tGap = tSorted[(prev + 1)..i].Where(a => !matches.ContainsKey(a)).Select(a => target.Functions[a]).ToArray();
                    var rGap = rSorted[(r1 + 1)..r2].Where(a => !usedRef.Contains(a) && referenceNames.ContainsKey(a))
                        .Select(a => reference.Functions[a]).ToArray();
                    foreach (var (tf, rf) in Lcs(tGap, rGap))
                    {
                        matches[tf.Start] = new RuntimeMatch(tf.Start, rf.Start, referenceNames[rf.Start], MatchMethod.Aligned);
                        usedRef.Add(rf.Start);
                        changed = true;
                    }
                }
            }
            prev = i;
        }
        return changed;
    }

    private static List<(FunctionFingerprint T, FunctionFingerprint R)> Lcs(FunctionFingerprint[] a, FunctionFingerprint[] b)
    {
        static bool Same(FunctionFingerprint x, FunctionFingerprint y) => x.Hash == y.Hash;
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                dp[i, j] = Same(a[i], b[j]) ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var result = new List<(FunctionFingerprint, FunctionFingerprint)>();
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if (Same(a[i], b[j])) { result.Add((a[i], b[j])); i++; j++; }
            else if (dp[i + 1, j] >= dp[i, j + 1]) i++;
            else j++;
        }
        return result;
    }

    /// <summary>
    /// Last resort for wrappers that are byte-identical AND call the same named functions as one or more reference
    /// functions (e.g. two C++ wrappers with the same body). Any such candidate behaves identically, so the first is
    /// used. Leaf functions without named callees are excluded: equal Linux code does not imply equal iOS behaviour.
    /// </summary>
    private static void EquivalenceRound(MatchSide target, MatchSide reference, IReadOnlyDictionary<ulong, string> referenceNames,
        Dictionary<ulong, RuntimeMatch> matches)
    {
        var refByKey = new Dictionary<string, ulong>();
        foreach (var f in reference.Functions.Values.OrderBy(f => f.Start))
        {
            if (f.OutgoingCalls.Length == 0 || !referenceNames.ContainsKey(f.Start)) continue;
            var names = f.OutgoingCalls.Select(c => referenceNames.TryGetValue(c, out var n) ? n
                : reference.Symbols.PltStubs.TryGetValue(c, out var p) ? "plt:" + p : null).ToArray();
            if (names.Any(n => n is null)) continue;
            refByKey.TryAdd(f.Hash.ToString("x") + "|" + string.Join("|", names), f.Start);
        }
        foreach (var f in target.Functions.Values)
        {
            if (matches.ContainsKey(f.Start) || f.OutgoingCalls.Length == 0) continue;
            var names = f.OutgoingCalls.Select(c => matches.TryGetValue(c, out var m) ? m.Name
                : target.Symbols.PltStubs.TryGetValue(c, out var p) ? "plt:" + p : null).ToArray();
            if (names.Any(n => n is null)) continue;
            if (refByKey.TryGetValue(f.Hash.ToString("x") + "|" + string.Join("|", names), out var r))
                matches[f.Start] = new RuntimeMatch(f.Start, r, referenceNames[r], MatchMethod.Equivalent);
        }
    }

    private static bool ContextRound(MatchSide target, MatchSide reference, IReadOnlyDictionary<ulong, string> referenceNames,
        Dictionary<ulong, RuntimeMatch> matches, HashSet<ulong> usedRef)
    {
        // Key = fingerprint + callee names. Only functions whose callees are ALL identified take part, so the key
        // is fully determined on both sides.
        string? TargetKey(FunctionFingerprint f)
        {
            if (f.OutgoingCalls.Length == 0) return null;
            var parts = new string[f.OutgoingCalls.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var c = f.OutgoingCalls[i];
                if (matches.TryGetValue(c, out var m)) parts[i] = m.Name;
                else if (target.Symbols.PltStubs.TryGetValue(c, out var imp)) parts[i] = "plt:" + imp;
                else return null;
            }
            return f.Hash.ToString("x") + "|" + string.Join("|", parts);
        }

        string? RefKey(FunctionFingerprint f)
        {
            if (f.OutgoingCalls.Length == 0) return null;
            var parts = new string[f.OutgoingCalls.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var c = f.OutgoingCalls[i];
                if (referenceNames.TryGetValue(c, out var n)) parts[i] = n;
                else if (reference.Symbols.PltStubs.TryGetValue(c, out var imp)) parts[i] = "plt:" + imp;
                else return null;
            }
            return f.Hash.ToString("x") + "|" + string.Join("|", parts);
        }

        var tKeys = new Dictionary<string, List<FunctionFingerprint>>();
        foreach (var f in target.Functions.Values)
        {
            if (matches.ContainsKey(f.Start)) continue;
            var k = TargetKey(f);
            if (k is null) continue;
            if (!tKeys.TryGetValue(k, out var l)) tKeys[k] = l = new();
            l.Add(f);
        }
        if (tKeys.Count == 0) return false;

        var rKeys = new Dictionary<string, List<FunctionFingerprint>>();
        foreach (var f in reference.Functions.Values)
        {
            if (usedRef.Contains(f.Start) || !referenceNames.ContainsKey(f.Start)) continue;
            var k = RefKey(f);
            if (k is null || !tKeys.ContainsKey(k)) continue;
            if (!rKeys.TryGetValue(k, out var l)) rKeys[k] = l = new();
            l.Add(f);
        }

        bool changed = false;
        foreach (var (k, tl) in tKeys)
        {
            if (tl.Count != 1 || !rKeys.TryGetValue(k, out var rl) || rl.Count != 1) continue;
            var t = tl[0];
            var r = rl[0];
            matches[t.Start] = new RuntimeMatch(t.Start, r.Start, referenceNames[r.Start], MatchMethod.Propagated);
            usedRef.Add(r.Start);
            changed = true;
        }
        return changed;
    }
}
