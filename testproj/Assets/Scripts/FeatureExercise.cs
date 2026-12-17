// Exercises a broad set of C# / IL2CPP code paths and logs deterministic results.
//
// Two purposes:
//  1. The reference IL2CPP build only keeps runtime helpers that generated code calls. Broad coverage here
//     means more libil2cpp codegen helpers get a name we can match against.
//  2. Test oracle for the translator: the native build and the translated build must print identical
//     "BONK-TEST <name> <result>" lines (results reflect x86-64 semantics where C# leaves them unspecified).
//
// Run with "-bonk-exit" on the command line to quit automatically after the tests.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AOT;
using UnityEngine;

public class FeatureExercise : MonoBehaviour
{
    private int _passed, _failed;

    private IEnumerator Start()
    {
        Run("arith.int", Arith.Integers);
        Run("arith.float", Arith.Floats);
        Run("arith.convert", Arith.Conversions);
        Run("arith.checked", Arith.Checked);
        Run("arith.decimal", Arith.Decimals);
        Run("string.basic", Strings.Basic);
        Run("string.format", Strings.Format);
        Run("string.parse", Strings.Parse);
        Run("string.regex", Strings.Regexes);
        Run("string.encoding", Strings.Encodings);
        Run("coll.list", Collections.Lists);
        Run("coll.dict", Collections.Dictionaries);
        Run("coll.misc", Collections.Misc);
        Run("coll.array", Collections.Arrays);
        Run("linq", Collections.Linq);
        Run("generic.basic", Generics.Basic);
        Run("generic.virtual", Generics.VirtualGenericMethods);
        Run("generic.variance", Generics.Variance);
        Run("dispatch", Dispatch.Run);
        Run("delegate", Delegates.Run);
        Run("exception", Exceptions.Run);
        Run("iterator", Iterators.Run);
        Run("async", Async.Run);
        Run("thread", Threads.Run);
        Run("struct", Structs.Run);
        Run("unsafe", Structs.Unsafe);
        Run("enum", Enums.Run);
        Run("pattern", Patterns.Run);
        Run("reflection", Reflect.Run);
        Run("cctor", StaticInit.Run);
        Run("interop", Interop.Run);
        Run("gc", Gc.Run);
        Run("json", Json.Run);
        Run("unity.math", UnityApi.Math);
        Run("unity.objects", () => UnityApi.Objects(gameObject));

        int frames = 0;
        yield return StartCoroutine(CountFrames(3, n => frames = n));
        Log("coroutine", frames.ToString());

        Debug.Log($"BONK-TEST-DONE passed={_passed} failed={_failed}");
        if (Environment.GetCommandLineArgs().Contains("-bonk-exit"))
            Application.Quit(_failed == 0 ? 0 : 1);
    }

    private static IEnumerator CountFrames(int n, Action<int> done)
    {
        int i = 0;
        for (; i < n; i++) yield return null;
        done(i);
    }

    private void Run(string name, Func<string> test)
    {
        try
        {
            Log(name, test());
            _passed++;
        }
        catch (Exception e)
        {
            Log(name, "EXCEPTION " + e.GetType().Name + ": " + e.Message);
            _failed++;
        }
    }

    private static void Log(string name, string result) => Debug.Log("BONK-TEST " + name + " " + result);
}

internal static class Arith
{
    public static string Integers()
    {
        int a = int.MaxValue, b = -7;
        long l = long.MinValue / 3;
        uint u = 0xDEADBEEF;
        ulong ul = 0xFEDCBA9876543210UL;
        unchecked
        {
            var r = new long[]
            {
                a + 1, a * 3, b / 2, b % 3, b >> 1, (long)((uint)b >> 1), (u * 2654435761u) >> 7,
                (long)(ul >> 3), (long)(ul * 31), l * 7, (long)(ul / 12345), (long)(ul % 977),
                BitRot(0x12345678u, 13), PopCount(ul), (sbyte)200, (short)70000, (byte)(-1),
                Math.Abs(b), Math.Max(a, b), Math.Sign(b), Math.BigMul(a, a) >> 32, a & ~0xFF, a ^ 0x5555, (long)~ul,
            };
            return string.Join(",", r);
        }
    }

    private static long BitRot(uint x, int n) => (x << n) | (x >> (32 - n));

    private static long PopCount(ulong x)
    {
        long c = 0;
        while (x != 0) { x &= x - 1; c++; }
        return c;
    }

    public static string Floats()
    {
        double d = 1.0 / 3.0, nan = double.NaN, negZero = -0.0;
        float f = 1e-40f; // denormal
        var r = new double[]
        {
            Math.Sqrt(2), Math.Sin(1), Math.Cos(1), Math.Tan(0.5), Math.Atan2(1, -1), Math.Exp(1), Math.Log(10),
            Math.Pow(2.5, 3.5), Math.Floor(-1.5), Math.Ceiling(-1.5), Math.Round(2.5), Math.Round(3.5),
            Math.Round(-2.5, MidpointRounding.AwayFromZero), Math.Truncate(-7.9), d * 3, f * 1e10f,
            Math.Min(nan, 1.0), Math.Max(1.0, nan), Math.Min(negZero, 0.0), 1.0 / negZero, (float)d, Math.IEEERemainder(10, 3),
            (double)(float)Math.PI, Math.Abs(-0.0), 0.1 + 0.2, 1e308 * 10, (nan == nan) ? 1 : 0, (nan < 1) ? 1 : 0,
        };
        return string.Join(",", r.Select(x => BitConverter.DoubleToInt64Bits(x).ToString("X")));
    }

    public static string Conversions()
    {
        double[] inputs = { 1.5, -1.5, 2147483647.9, -2147483649.0, 1e20, -1e20, double.NaN, 4294967295.5, 9.2e18, -0.0 };
        var sb = new StringBuilder();
        foreach (var x in inputs)
        {
            unchecked
            {
                sb.Append((int)x).Append('|').Append((long)x).Append('|').Append((uint)x).Append('|')
                  .Append((ulong)x).Append('|').Append((int)(float)x).Append('|').Append((short)x).Append(';');
            }
        }
        sb.Append((float)16777217).Append(';').Append((double)ulong.MaxValue).Append(';').Append((float)long.MinValue);
        return sb.ToString();
    }

    public static string Checked()
    {
        int caught = 0;
        int big = int.MaxValue;
        try { checked { big++; } } catch (OverflowException) { caught++; }
        try { checked { _ = (byte)Environment.ProcessorCount * 1000; } } catch (OverflowException) { caught += 10; }
        try { int z = 0; _ = 10 / z; } catch (DivideByZeroException) { caught += 100; }
        double huge = 3e10;
        try { checked { _ = (int)huge; } } catch (OverflowException) { caught += 10000; }
        return caught.ToString();
    }

    public static string Decimals()
    {
        decimal a = 1234567.891m, b = 3m;
        return string.Join(",", a / b, a * b, decimal.Round(a / b, 4), a % b, (double)(a / b), decimal.Parse("79228162514264337593543950335"), -a);
    }
}

internal static class Strings
{
    public static string Basic()
    {
        var s = "Hello, Bonk World";
        var sb = new StringBuilder();
        sb.Append(s.ToUpperInvariant()).Append('|').Append(s.Substring(7, 4)).Append('|').Append(s.IndexOf("World", StringComparison.Ordinal))
          .Append('|').Append(s.Replace("o", "0")).Append('|').Append(string.Join("+", s.Split(' ', ','))).Append('|')
          .Append(s.PadLeft(20, '*')).Append('|').Append(s.Trim('H', 'd')).Append('|').Append(s.Contains("Bonk")).Append('|')
          .Append(string.Concat(s.Reverse())).Append('|').Append(s.StartsWith("Hell")).Append('|').Append(char.IsLetter(s[5]))
          .Append('|').Append(string.CompareOrdinal("abc", "abd")).Append('|').Append(new string('x', 3)).Append('|').Append(s.Length);
        sb.Insert(0, "[").Append(']').Replace("WORLD", "W");
        return sb.ToString();
    }

    public static string Format()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double v = 12345.6789;
        return string.Join(";",
            v.ToString("F2", inv), v.ToString("E3", inv), v.ToString("N1", inv), 255.ToString("X8"), 0.5f.ToString("P0", inv),
            string.Format(inv, "{0,8:0.00}|{1,-5}|{2:D4}", v, "ab", 42), $"{v:0.#}".Length, 1e21.ToString(inv), (-0.0).ToString(inv),
            float.MaxValue.ToString("R", inv), new DateTime(2024, 2, 29, 13, 45, 0).ToString("yyyy-MM-dd HH:mm", inv),
            TimeSpan.FromSeconds(3725.5).ToString(), Guid.Parse("01234567-89ab-cdef-0123-456789abcdef").ToString("N"));
    }

    public static string Parse()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool ok = int.TryParse("-12345", out var i);
        bool bad = int.TryParse("12a", out _);
        return string.Join(",", ok, i, bad, long.Parse("9223372036854775807"), double.Parse("3.14159e2", inv),
            float.Parse("-0.000125", inv), Convert.ToInt32("7fffffff", 16), Convert.ToString(-1, 2).Length, bool.Parse("True"),
            (int)Enum.Parse(typeof(DayOfWeek), "Friday"));
    }

    public static string Regexes()
    {
        var re = new Regex(@"(?<word>[a-z]+)(?<num>\d+)", RegexOptions.IgnoreCase);
        var m = re.Matches("abc123 DEF45 x9 no");
        var parts = m.Cast<Match>().Select(x => x.Groups["word"].Value + ":" + x.Groups["num"].Value);
        return string.Join(",", parts) + "|" + Regex.Replace("a-b--c", "-+", "_") + "|" + Regex.IsMatch("2024-01-01", @"^\d{4}-\d\d-\d\d$");
    }

    public static string Encodings()
    {
        var text = "Bönk ⚡ 🎮";
        var utf8 = Encoding.UTF8.GetBytes(text);
        var utf16 = Encoding.Unicode.GetBytes(text);
        return string.Join(",", utf8.Length, utf16.Length, Convert.ToBase64String(utf8), Encoding.UTF8.GetString(utf8) == text,
            BitConverter.ToString(BitConverter.GetBytes(0x0102030405060708L)), BitConverter.ToSingle(BitConverter.GetBytes(1.5f), 0));
    }
}

internal static class Collections
{
    private struct Pt { public int X, Y; public Pt(int x, int y) { X = x; Y = y; } }

    public static string Lists()
    {
        var rnd = new System.Random(1234);
        var list = Enumerable.Range(0, 50).Select(_ => rnd.Next(1000)).ToList();
        list.Sort((a, b) => b.CompareTo(a));
        list.RemoveAll(x => x % 3 == 0);
        list.Insert(2, -1);
        list.Reverse(1, 5);
        var pts = new List<Pt> { new Pt(3, 1), new Pt(1, 2), new Pt(2, 0) };
        pts.Sort((a, b) => a.X - b.X);
        return string.Join(",", list.Take(15)) + "|" + list.Count + "|" + list.IndexOf(-1) + "|" + list.BinarySearch(500) +
               "|" + string.Join(",", pts.Select(p => p.X * 10 + p.Y)) + "|" + list.Contains(42) + "|" + list.ConvertAll(x => x / 2).Sum();
    }

    public static string Dictionaries()
    {
        var d = new Dictionary<string, int>();
        for (int i = 0; i < 100; i++) d["k" + (i * 7 % 31)] = i;
        d.Remove("k3");
        var sd = new SortedDictionary<int, string>();
        foreach (var kv in d) sd[kv.Value] = kv.Key;
        var byStruct = new Dictionary<(int, int), string> { [(1, 2)] = "a", [(2, 1)] = "b" };
        var byEnum = new Dictionary<DayOfWeek, int> { [DayOfWeek.Monday] = 1, [DayOfWeek.Sunday] = 7 };
        return d.Count + "|" + d["k5"] + "|" + d.TryGetValue("k3", out var v3) + v3 + "|" + string.Join(",", sd.Keys.Take(10)) +
               "|" + byStruct[(2, 1)] + "|" + byEnum[DayOfWeek.Sunday] + "|" + d.ContainsValue(99) + "|" + string.Join(",", d.Keys.OrderBy(k => k, StringComparer.Ordinal).Take(5));
    }

    public static string Misc()
    {
        var hs = new HashSet<int>(Enumerable.Range(0, 20));
        hs.IntersectWith(new[] { 1, 3, 5, 7, 9, 11, 40 });
        hs.UnionWith(new[] { 100, 200 });
        var q = new Queue<string>(new[] { "a", "b", "c" });
        q.Enqueue("d"); q.Dequeue();
        var st = new Stack<double>(); st.Push(1.5); st.Push(2.5); st.Pop();
        var ll = new LinkedList<int>(new[] { 1, 2, 3 }); ll.AddFirst(0); ll.AddAfter(ll.Find(2)!, 9); ll.RemoveLast();
        var bits = new BitArray(70); bits[3] = true; bits[69] = true;
        var sl = new SortedList<string, int> { { "b", 2 }, { "a", 1 }, { "c", 3 } };
        return string.Join(",", hs.OrderBy(x => x)) + "|" + string.Join("", q) + "|" + st.Peek() + "|" + string.Join(",", ll) + "|" +
               bits.Cast<bool>().Count(b => b) + "|" + string.Join("", sl.Keys) + "|" + new ArrayList { 1, "two", 3.0 }.Count;
    }

    public static string Arrays()
    {
        var grid = new int[4, 5];
        for (int y = 0; y < 4; y++) for (int x = 0; x < 5; x++) grid[y, x] = y * 10 + x;
        var jag = new int[3][]; for (int i = 0; i < 3; i++) jag[i] = Enumerable.Repeat(i, i + 1).ToArray();
        var arr = new[] { 5, 3, 9, 1, 7 };
        Array.Sort(arr);
        Array.Resize(ref arr, 7);
        var copy = new long[7]; Array.Copy(arr, copy, 7);
        var objs = new object[] { 1, "s", 2.5, null! };
        var cube = new float[2, 2, 2]; cube[1, 1, 1] = 8;
        return grid[3, 4] + "," + grid.Length + "," + grid.GetLength(1) + "|" + string.Join(",", jag.Select(j => j.Sum())) + "|" +
               string.Join(",", arr) + "|" + Array.BinarySearch(arr, 0, 5, 7) + "|" + copy.Sum() + "|" + objs.Count(o => o is string) +
               "|" + cube[1, 1, 1] + "|" + Array.IndexOf(arr, 9) + "|" + string.Join(",", arr.Clone() is int[] c ? c.Length : -1);
    }

    public static string Linq()
    {
        var words = "the quick brown fox jumps over the lazy dog again and again".Split(' ');
        var groups = words.GroupBy(w => w.Length).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count());
        var zipped = words.Zip(Enumerable.Range(1, 100), (w, i) => w[0] + i.ToString()).Take(5);
        var dict = words.Distinct().ToDictionary(w => w, w => w.Length);
        var agg = words.Aggregate(0L, (acc, w) => acc * 31 + w.Length);
        var nested = Enumerable.Range(1, 4).SelectMany(i => Enumerable.Range(1, i), (i, j) => i * j).Where(x => x % 2 == 0);
        var lookup = words.ToLookup(w => w[0]);
        return string.Join(",", groups) + "|" + string.Join(",", zipped) + "|" + dict.Count + "|" + agg + "|" +
               string.Join(",", nested) + "|" + lookup['a'].Count() + "|" + words.Max(w => w.Length) + "|" +
               words.OrderByDescending(w => w.Length).ThenBy(w => w).First() + "|" + words.Skip(3).TakeWhile(w => w != "the").Count() +
               "|" + Enumerable.Range(0, 10).Average() + "|" + words.Any(w => w.Contains("z")) + "|" + words.All(w => w.Length > 1);
    }
}

internal static class Generics
{
    private class Box<T>
    {
        public static int Instances;
        public readonly T Value;
        public Box(T v) { Value = v; Instances++; }
        public TOut Map<TOut>(Func<T, TOut> f) => f(Value);
    }

    private struct Pair<TA, TB> where TA : IComparable<TA>
    {
        public TA A; public TB B;
        public int CompareA(TA other) => A.CompareTo(other);
    }

    private static T MaxOf<T>(IEnumerable<T> items) where T : struct, IComparable<T>
    {
        T best = default;
        bool first = true;
        foreach (var it in items) { if (first || it.CompareTo(best) > 0) best = it; first = false; }
        return best;
    }

    private static string Describe<T>() => typeof(T).Name + (typeof(T).IsValueType ? "(v)" : "(r)") + (default(T) == null ? "n" : "d");

    public static string Basic()
    {
        var bi = new Box<int>(41); var bi2 = new Box<int>(1); var bs = new Box<string>("s");
        var p = new Pair<double, string> { A = 2.5, B = "x" };
        return string.Join(",", Box<int>.Instances, Box<string>.Instances, bi.Map(x => x + bi2.Value), bs.Map(s => s.Length),
            MaxOf(new[] { 3, 9, 2 }), MaxOf(new[] { 1.5f, -2f }), MaxOf(new[] { 'a', 'z', 'q' }), p.CompareA(3.0),
            Describe<int>(), Describe<string>(), Describe<int?>(), Describe<List<Box<int>>>(), Describe<Dictionary<string, Pair<int, int>>>());
    }

    private abstract class Visitor
    {
        public abstract string Visit<T>(T value);
        public virtual string Both<TA, TB>(TA a, TB b) => Visit(a) + "&" + Visit(b);
    }

    private sealed class ShowVisitor : Visitor
    {
        public override string Visit<T>(T value) => typeof(T).Name + "=" + value;
        public override string Both<TA, TB>(TA a, TB b) => "[" + base.Both(a, b) + "]";
    }

    private interface IConverter { TOut Convert<TIn, TOut>(TIn x) where TOut : new(); }
    private sealed class Conv : IConverter { public TOut Convert<TIn, TOut>(TIn x) where TOut : new() => new TOut(); }

    public static string VirtualGenericMethods()
    {
        Visitor v = new ShowVisitor();
        IConverter c = new Conv();
        return v.Visit(5) + "," + v.Visit("s") + "," + v.Visit(1.5) + "," + v.Both(1, 'c') + "," + v.Both("a", (byte)7) + "," +
               c.Convert<int, List<int>>(1).Count + "," + c.Convert<string, StringBuilder>("x").Append(1).Length;
    }

    private interface IProducer<out T> { T Make(); }
    private interface IConsumer<in T> { string Eat(T x); }
    private sealed class StrProducer : IProducer<string> { public string Make() => "made"; }
    private sealed class ObjConsumer : IConsumer<object> { public string Eat(object x) => "ate " + x; }

    public static string Variance()
    {
        IProducer<object> po = new StrProducer();
        IConsumer<string> cs = new ObjConsumer();
        IEnumerable<object> e = new List<string> { "a", "b" };
        Func<object> fo = new Func<string>(() => "f");
        Action<string> asf = new Action<object>(o => { });
        return po.Make() + "," + cs.Eat("s") + "," + e.Count() + "," + fo() + "," + (asf != null) + "," + (po is IProducer<string>);
    }
}

internal static class Dispatch
{
    private interface IShape { double Area(); string Name { get; } }
    private interface INamed { string Name { get; } }
    private abstract class Shape : IShape, INamed
    {
        public abstract double Area();
        public virtual string Name => GetType().Name;
        string INamed.Name => "named:" + Name;
        public override string ToString() => Name + "@" + Area().ToString("F1");
    }
    private class Circle : Shape { public double R = 1; public override double Area() => Math.PI * R * R; }
    private class Square : Shape { public double S = 2; public override double Area() => S * S; public override string Name => "Sq"; }
    private sealed class BigSquare : Square { public override double Area() => base.Area() * 10; }
    private struct Tri : IShape { public double B, H; public double Area() => B * H / 2; public string Name => "Tri"; }

    private static double TotalArea<T>(T[] shapes) where T : IShape
    {
        double t = 0;
        foreach (var s in shapes) t += s.Area(); // constrained call, no boxing for structs
        return t;
    }

    public static string Run()
    {
        var shapes = new Shape[] { new Circle(), new Square(), new BigSquare() };
        IShape boxed = new Tri { B = 3, H = 4 };
        var tris = new[] { new Tri { B = 1, H = 1 }, new Tri { B = 2, H = 2 } };
        return string.Join(",", shapes.Select(s => s.ToString())) + "|" + boxed.Area() + "|" + TotalArea(tris) + "|" +
               ((INamed)shapes[1]).Name + "|" + shapes.OfType<Square>().Count() + "|" + (shapes[2] is Square sq ? sq.S : -1) +
               "|" + boxed.Equals(new Tri { B = 3, H = 4 }) + "|" + new Circle().GetHashCode().GetType().Name;
    }
}

internal sealed class Delegates
{
    private event Action<int> OnTick;
    private int _sum;

    private static int Twice(int x) => x * 2;
    private int AddSum(int x) => _sum += x;
    private delegate long Op(long a, long b);

    public static string Run()
    {
        var self = new HostHolder();
        var funcs = new List<Func<int>>();
        for (int i = 0; i < 5; i++) { int captured = i; funcs.Add(() => captured * captured); }
        Func<int, int> twice = Twice;
        Func<int, Func<int, int>> adder = a => b => a + b;
        Op mul = (a, b) => a * b;
        Action<StringBuilder> multi = sb => sb.Append('a');
        multi += sb => sb.Append('b');
        multi += sb => sb.Append('c');
        multi -= multi.GetInvocationList()[1] as Action<StringBuilder>;
        var sbr = new StringBuilder(); multi(sbr);
        var inst = new Delegates();
        inst.OnTick += x => inst._sum += x;
        inst.OnTick += x => inst.AddSum(x * 10);
        inst.OnTick?.Invoke(3);
        Func<string> virt = ((object)42).ToString;
        Predicate<int> even = x => (x & 1) == 0;
        Comparison<string> byLen = (a, b) => a.Length.CompareTo(b.Length);
        var words = new List<string> { "ccc", "a", "bb" }; words.Sort(byLen);
        var dyn = ((Func<int, int, int>)Math.Max).DynamicInvoke(3, 9);
        return string.Join(",", funcs.Select(f => f())) + "|" + twice(21) + "|" + adder(10)(5) + "|" + mul(6, 7) + "|" + sbr + "|" +
               inst._sum + "|" + virt() + "|" + even(4) + even(5) + "|" + string.Join("", words) + "|" + dyn + "|" +
               twice.Method.Name + "|" + self.Fire();
    }

    private sealed class HostHolder
    {
        private readonly List<Action> _queue = new();
        private int _counter;
        public string Fire()
        {
            for (int i = 0; i < 3; i++) _queue.Add(() => _counter += 2);
            _queue.ForEach(a => a());
            return _counter.ToString();
        }
    }
}

internal static class Exceptions
{
    private sealed class BonkException : Exception
    {
        public readonly int Code;
        public BonkException(int code, Exception inner = null) : base("bonk " + code, inner) { Code = code; }
    }

    private static int Thrower(int mode)
    {
        switch (mode)
        {
            case 0: throw new BonkException(7);
            case 1: object o = "str"; return (int)o;
            case 2: int[] a = new int[2]; return a[5];
            case 3: string s = null; return s.Length;
            case 4: throw new InvalidOperationException("inv");
            default: return mode;
        }
    }

    public static string Run()
    {
        var log = new StringBuilder();
        for (int mode = 0; mode < 6; mode++)
        {
            try
            {
                log.Append("try").Append(mode);
                log.Append("=").Append(Thrower(mode));
            }
            catch (BonkException e) when (e.Code == 7) { log.Append(":bonk7"); }
            catch (InvalidCastException) { log.Append(":cast"); }
            catch (IndexOutOfRangeException) { log.Append(":index"); }
            catch (NullReferenceException) { log.Append(":null"); }
            catch (Exception e) { log.Append(":other-").Append(e.GetType().Name); }
            finally { log.Append(";"); }
        }

        try { Rethrow(); }
        catch (BonkException e) { log.Append("rethrow:").Append(e.Code).Append(e.InnerException?.Message); }

        log.Append("|finally-return:").Append(FinallyReturn());
        log.Append("|nested:").Append(Nested());
        log.Append("|loop:").Append(LoopWithTry());
        using (var d = new Disp(log)) log.Append("|using");
        try { Func<int> f = () => Thrower(0); f(); } catch (BonkException) { log.Append("|via-delegate"); }
        try { var _ = new List<int>()[3]; } catch (ArgumentOutOfRangeException) { log.Append("|argrange"); }
        try { throw new AggregateException(new BonkException(1), new BonkException(2)); }
        catch (AggregateException ae) { log.Append("|agg").Append(ae.InnerExceptions.Count); }
        return log.ToString();
    }

    private static void Rethrow()
    {
        try { throw new BonkException(42, new Exception("inner")); }
        catch (BonkException) { throw; }
    }

    private static int FinallyReturn()
    {
        int x = 1;
        try { return x; }
        finally { x = 99; }
    }

    private static string Nested()
    {
        var sb = new StringBuilder();
        try
        {
            try { throw new BonkException(1); }
            finally { sb.Append("f1"); }
        }
        catch (BonkException) { sb.Append("c1"); try { throw new BonkException(2); } catch (BonkException e) { sb.Append("c").Append(e.Code); } }
        finally { sb.Append("f2"); }
        return sb.ToString();
    }

    private static int LoopWithTry()
    {
        int total = 0;
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (i == 3) continue;
                if (i == 8) break;
                if (i % 2 == 0) throw new BonkException(i);
                total += i;
            }
            catch (BonkException e) { total += e.Code * 100; }
            finally { total += 1000; }
        }
        return total;
    }

    private sealed class Disp : IDisposable
    {
        private readonly StringBuilder _sb;
        public Disp(StringBuilder sb) => _sb = sb;
        public void Dispose() => _sb.Append("-disposed");
    }
}

internal static class Iterators
{
    private static IEnumerable<int> Fib(int n)
    {
        int a = 0, b = 1;
        for (int i = 0; i < n; i++) { yield return a; (a, b) = (b, a + b); }
    }

    private static IEnumerable<string> WithFinally(List<string> log)
    {
        try
        {
            yield return "x";
            yield return "y";
            yield break;
        }
        finally { log.Add("cleanup"); }
    }

    private static IEnumerable<T> Interleave<T>(IEnumerable<T> a, IEnumerable<T> b)
    {
        using var ea = a.GetEnumerator();
        using var eb = b.GetEnumerator();
        while (true)
        {
            bool ha = ea.MoveNext(), hb = eb.MoveNext();
            if (!ha && !hb) yield break;
            if (ha) yield return ea.Current;
            if (hb) yield return eb.Current;
        }
    }

    public static string Run()
    {
        var log = new List<string>();
        var first = WithFinally(log).First();
        return string.Join(",", Fib(15)) + "|" + first + string.Join("", log) + "|" + string.Join("", Interleave("ace", "bdfgh")) +
               "|" + Fib(40).Last();
    }
}

internal static class Async
{
    private static async Task<int> AddAsync(int a, int b)
    {
        await Task.CompletedTask;
        return a + b;
    }

    private static async ValueTask<string> ChainAsync()
    {
        int x = await AddAsync(1, 2);
        int y = await AddAsync(x, 10);
        try { await ThrowAsync(); }
        catch (InvalidOperationException) { y += 100; }
        return "v" + y;
    }

    private static async Task ThrowAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException();
    }

    public static string Run()
    {
        var t = Task.Run(() => ChainAsync().AsTask());
        var all = Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i * i)));
        var any = Task.WhenAny(Task.FromResult(5));
        var cont = Task.FromResult(3).ContinueWith(p => p.Result * 2);
        return t.Result + "|" + all.Result.Sum() + "|" + any.Result.Result + "|" + cont.Result + "|" + AddAsync(20, 22).Result;
    }
}

internal static class Threads
{
    [ThreadStatic] private static int _perThread;
    private static int _shared;
    private static long _sharedLong;
    private static readonly object Gate = new();
    private static volatile bool _flag;

    public static string Run()
    {
        _shared = 0; _sharedLong = 0;
        int lockedCounter = 0;
        var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
        {
            _perThread = t + 1;
            for (int i = 0; i < 10000; i++)
            {
                Interlocked.Increment(ref _shared);
                Interlocked.Add(ref _sharedLong, _perThread);
                lock (Gate) lockedCounter++;
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        int cas = 5;
        int prev = Interlocked.CompareExchange(ref cas, 9, 5);
        int ex = Interlocked.Exchange(ref cas, 1);
        _flag = true;
        var mre = new ManualResetEventSlim(false);
        int fromPool = 0;
        ThreadPool.QueueUserWorkItem(_ => { fromPool = 77; mre.Set(); });
        mre.Wait(5000);
        int parallelSum = 0;
        Parallel.For(0, 100, i => Interlocked.Add(ref parallelSum, i));
        var sem = new SemaphoreSlim(2); sem.Wait(); sem.Release();
        return _shared + "," + _sharedLong + "," + lockedCounter + "," + prev + "," + ex + "," + cas + "," + _flag + "," + fromPool + "," +
               parallelSum + "," + _perThread + "," + sem.CurrentCount;
    }
}

internal static class Structs
{
    [StructLayout(LayoutKind.Explicit)]
    private struct Union { [FieldOffset(0)] public float F; [FieldOffset(0)] public uint U; [FieldOffset(0)] public byte B0; }

    private struct Big { public long A, B, C, D, E; public Vector3 V; public double X; }

    private static Big Mutate(Big b) { b.A++; b.V.x += 1; return b; }
    private static void ByRef(ref Big b) { b.B += 10; }
    private static double ByIn(in Big b) => b.X + b.C;
    private static ref int Pick(int[] arr, int i) => ref arr[i];

    public static string Run()
    {
        var u = new Union { F = 1.0f };
        var big = new Big { A = 1, B = 2, C = 3, V = new Vector3(1, 2, 3), X = 0.5 };
        var m = Mutate(big);
        ByRef(ref big);
        var arr = new[] { 1, 2, 3 };
        Pick(arr, 1) = 20;
        int? n1 = 5, n2 = null;
        object boxed = 42;
        int unboxed = (int)boxed;
        (int q, string w) tup = (7, "t");
        var (qq, ww) = tup;
        var kv = new KeyValuePair<int, Big>(1, big);
        return u.U.ToString("X") + "," + u.B0 + "," + big.A + m.A + "," + m.V.x + "," + big.B + "," + ByIn(big) + "," + string.Join("", arr) + "," +
               (n1 + n2).HasValue + "," + (n1 * 2) + "," + (n2 ?? -1) + "," + unboxed + "," + boxed.GetType().Name + "," + qq + ww + "," +
               kv.Value.C + "," + Marshal.SizeOf<Big>() + "," + big.Equals(m) + "," + EqualityComparer<Big>.Default.Equals(big, big);
    }

    public static unsafe string Unsafe()
    {
        Span<int> span = stackalloc int[16];
        for (int i = 0; i < span.Length; i++) span[i] = i * i;
        int sum = 0;
        fixed (int* p = &span[0]) { for (int* q = p; q < p + 16; q += 3) sum += *q; }
        var bytes = new byte[8];
        fixed (byte* b = bytes) { *(long*)b = 0x0102030405060708; }
        ReadOnlySpan<char> chars = "hello world".AsSpan(6);
        Vector3 v = new Vector3(1, 2, 3);
        float* fp = (float*)&v;
        return sum + "," + bytes[0] + "," + chars.ToString() + "," + fp[2] + "," + sizeof(Vector3) + "," + span.Slice(3, 2)[1];
    }
}

internal static class Enums
{
    [Flags] private enum Perm : byte { None = 0, Read = 1, Write = 2, Exec = 4, All = Read | Write | Exec }
    private enum Big : long { A = long.MaxValue, B = -5 }

    public static string Run()
    {
        var p = Perm.Read | Perm.Exec;
        string Name(DayOfWeek d) => d switch { DayOfWeek.Saturday or DayOfWeek.Sunday => "weekend", _ => "weekday" };
        return p + "," + p.HasFlag(Perm.Exec) + "," + Perm.All + "," + (Perm)8 + "," + Enum.GetNames(typeof(Perm)).Length + "," +
               Big.B + "," + (long)Big.A + "," + Name(DayOfWeek.Sunday) + Name(DayOfWeek.Monday) + "," +
               Enum.IsDefined(typeof(Perm), (byte)3) + "," + ((Perm)Enum.Parse(typeof(Perm), "Write, Read")).ToString() + "," + p.CompareTo(Perm.Write);
    }
}

internal static class Patterns
{
    private sealed class Point { public int X { get; set; } public int Y { get; set; } }

    private static string Classify(object o) => o switch
    {
        null => "null",
        int i when i < 0 => "neg",
        int and > 100 => "big",
        int i => "int" + i,
        string { Length: 0 } => "empty",
        string s => "str" + s.Length,
        Point { X: 0, Y: var y } => "yaxis" + y,
        Point p => $"pt{p.X},{p.Y}",
        IEnumerable<int> e => "seq" + e.Count(),
        _ => o.GetType().Name,
    };

    public static string Run() => string.Join(",", new object[]
        { null!, -3, 500, 7, "", "abc", new Point { Y = 4 }, new Point { X = 1, Y = 2 }, new[] { 1, 2 }, 1.5 }.Select(Classify));
}

internal static class Reflect
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class TagAttribute : Attribute { public string Value; public TagAttribute(string v) => Value = v; }

    [Tag("subject")]
    public sealed class Subject
    {
        public int Field = 5;
        public string Prop { get; set; } = "p";
        [Tag("m")] public int Add(int a, int b) => a + b + Field;
        public static string Static(string s) => s + "!";
    }

    public static string Run()
    {
        var t = typeof(Subject);
        var obj = Activator.CreateInstance(t);
        var add = t.GetMethod("Add");
        var res = add.Invoke(obj, new object[] { 1, 2 });
        var stat = t.GetMethod("Static", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { "hi" });
        t.GetField("Field").SetValue(obj, 10);
        t.GetProperty("Prop").SetValue(obj, "q");
        var tag = t.GetCustomAttribute<TagAttribute>()?.Value;
        var mtag = add.GetCustomAttribute<TagAttribute>()?.Value;
        var gen = typeof(List<>).MakeGenericType(typeof(int));
        var list = (IList)Activator.CreateInstance(gen); list.Add(3);
        return res + "," + stat + "," + ((Subject)obj).Field + ((Subject)obj).Prop + "," + tag + mtag + "," + t.GetMethods().Length + "," +
               gen.Name + list.Count + "," + typeof(Subject).FullName + "," + (Type.GetType("System.String") == typeof(string)) + "," +
               t.GetFields().Length + "," + typeof(Dictionary<int, string>).GetGenericArguments()[1].Name;
    }
}

internal static class StaticInit
{
    private static readonly List<string> Order = new();

    private static class Lazy1 { public static readonly int V; static Lazy1() { Order.Add("L1"); V = 11; } }
    private static class Lazy2 { public static readonly int V = Compute(); private static int Compute() { Order.Add("L2"); return 22; } }
    private sealed class WithCctor { public static int Count; static WithCctor() { Order.Add("W"); Count = 100; } public WithCctor() { Count++; } }

    public static string Run()
    {
        Order.Add("start");
        int a = Lazy1.V;
        new WithCctor(); new WithCctor();
        int b = Lazy2.V;
        var lazy = new Lazy<string>(() => { Order.Add("lazy"); return "LZ"; });
        Order.Add("before-lazy");
        return a + "," + b + "," + WithCctor.Count + "," + lazy.Value + lazy.Value + "," + string.Join(">", Order);
    }
}

internal static class Interop
{
    [DllImport("__Internal")] private static extern UIntPtr bonk_strlen(string s);
    [DllImport("__Internal")] private static extern int bonk_abs(int x);
    [DllImport("__Internal")] private static extern unsafe void bonk_sort_ints(int* items, int count, IntPtr compare);
    [DllImport("__Internal")] private static extern Native bonk_scale_struct(Native s, int factor);
    [DllImport("__Internal")] private static extern double bonk_mix(int i, double d, float f, long l, byte b);

    [StructLayout(LayoutKind.Sequential)] private struct Native { public int A; public double B; public byte C; }

    private unsafe delegate int CompareFn(int* a, int* b);

    [MonoPInvokeCallback(typeof(CompareFn))]
    private static unsafe int CompareDesc(int* a, int* b) => *b - *a;

    private static readonly unsafe CompareFn KeepAlive = CompareDesc;

    public static unsafe string Run()
    {
        var sb = new StringBuilder();
        sb.Append(bonk_strlen("bonkport").ToUInt64()).Append(',').Append(bonk_abs(-17)).Append(',');
        var data = new[] { 5, 1, 4, 2, 3 };
        fixed (int* p = data) bonk_sort_ints(p, data.Length, Marshal.GetFunctionPointerForDelegate(KeepAlive));
        sb.Append(string.Join("", data)).Append(',');
        var scaled = bonk_scale_struct(new Native { A = 3, B = 2.5, C = 9 }, 3);
        sb.Append(scaled.A).Append('/').Append(scaled.B).Append('/').Append(scaled.C).Append(',');
        sb.Append(bonk_mix(1, 2.5, 0.25f, 1L << 40, 200)).Append(',');

        IntPtr mem = Marshal.AllocHGlobal(64);
        Marshal.StructureToPtr(new Native { A = 3, B = 2.5, C = 9 }, mem, false);
        var back = Marshal.PtrToStructure<Native>(mem);
        Marshal.WriteInt32(mem, 32, 0x7eadbeef);
        sb.Append(back.A).Append(back.B).Append(back.C).Append(',').Append(Marshal.ReadInt32(mem, 32).ToString("X")).Append(',');
        IntPtr str = Marshal.StringToHGlobalAnsi("ansi");
        sb.Append(Marshal.PtrToStringAnsi(str)).Append(',').Append(Marshal.SizeOf<Native>());
        Marshal.FreeHGlobal(str);
        Marshal.FreeHGlobal(mem);
        var gch = GCHandle.Alloc(data, GCHandleType.Pinned);
        sb.Append(',').Append(*(int*)gch.AddrOfPinnedObject());
        gch.Free();
        return sb.ToString();
    }
}

internal static class Gc
{
    private sealed class Finalizable { public static int Finalized; ~Finalizable() { Interlocked.Increment(ref Finalized); } }

    public static string Run()
    {
        var weak = MakeWeak();
        for (int i = 0; i < 1000; i++) _ = new byte[1024];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var list = new List<object>();
        for (int i = 0; i < 20000; i++) list.Add(new string('a', i % 17));
        var cwt = new System.Runtime.CompilerServices.ConditionalWeakTable<object, string>();
        var key = new object(); cwt.Add(key, "attached");
        cwt.TryGetValue(key, out var attached);
        // Collection timing is not deterministic; only report what is.
        return list.Count + "," + attached + "," + (weak != null) + "," + (GC.GetTotalMemory(false) > 0);
    }

    private static WeakReference MakeWeak() { new Finalizable(); return new WeakReference(new object()); }
}

internal static class Json
{
    [Serializable] public class Save { public int level = 3; public string name = "bonk"; public float[] stats = { 1.5f, 2f }; public List<string> items = new() { "a" }; }

    public static string Run()
    {
        var unity = JsonUtility.ToJson(new Save());
        var back = JsonUtility.FromJson<Save>("{\"level\":9,\"name\":\"x\",\"stats\":[3],\"items\":[\"b\",\"c\"]}");
        var nj = Newtonsoft.Json.JsonConvert.SerializeObject(new Dictionary<string, object> { ["a"] = 1, ["b"] = new[] { 1.5, 2.5 }, ["c"] = null });
        var nback = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, List<int>>>("{\"x\":[1,2,3],\"y\":[]}");
        return unity + "|" + back.level + back.name + back.stats[0] + back.items.Count + "|" + nj + "|" + nback["x"].Sum() + nback["y"].Count;
    }
}

internal static class UnityApi
{
    public static string Math()
    {
        var a = new Vector3(1, 2, 3);
        var b = new Vector3(-2, 0.5f, 4);
        var q = Quaternion.Euler(30, 45, 60);
        var m = Matrix4x4.TRS(a, q, Vector3.one * 2);
        return string.Join(",", Vector3.Dot(a, b), Vector3.Cross(a, b), a.normalized, Vector3.Lerp(a, b, 0.25f), q * a,
            Quaternion.Angle(q, Quaternion.identity), m.MultiplyPoint3x4(b), Mathf.Clamp01(1.5f), Mathf.SmoothStep(0, 10, 0.3f),
            Mathf.PerlinNoise(0.3f, 0.7f), Mathf.Atan2(1, 2), new Color(0.2f, 0.4f, 0.6f).grayscale, Vector2.SignedAngle(Vector2.up, Vector2.left),
            Mathf.NextPowerOfTwo(100), Mathf.Approximately(0.1f + 0.2f, 0.3f), new Bounds(a, b).Contains(Vector3.zero));
    }

    public static string Objects(GameObject host)
    {
        var go = new GameObject("probe");
        go.transform.SetParent(host.transform, false);
        go.transform.localPosition = new Vector3(1, 2, 3);
        go.transform.localRotation = Quaternion.Euler(0, 90, 0);
        var child = UnityEngine.Object.Instantiate(go, go.transform);
        child.name = "child";
        var rb = go.AddComponent<Rigidbody>();
        rb.isKinematic = true;
        var col = go.AddComponent<BoxCollider>();
        col.size = Vector3.one * 2;
        bool hasRb = go.GetComponent<Rigidbody>() != null;
        int found = host.GetComponentsInChildren<Transform>().Length;
        var tag = go.CompareTag("Untagged");
        var res = go.transform.TransformPoint(Vector3.forward).ToString("F2") + "," + hasRb + "," + found + "," + tag + "," +
                  child.transform.parent.name + "," + go.transform.childCount + "," + (Application.platform == RuntimePlatform.LinuxPlayer || Application.platform == RuntimePlatform.IPhonePlayer);
        UnityEngine.Object.Destroy(go);
        return res;
    }
}
