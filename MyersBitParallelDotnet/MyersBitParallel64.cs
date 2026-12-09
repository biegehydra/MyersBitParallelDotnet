using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MyersBitParallel.Internal;

namespace MyersBitParallel;

/// <summary>
/// Single-word Myers bit-parallel Levenshtein engine for patterns up to
/// <see cref="MaxPatternLength"/> symbols. Operates on byte values
/// produced by a user-supplied <see cref="char"/>-to-<see cref="byte"/>
/// mapper that is invoked exactly 256 times at construction to populate
/// a lookup table; the hot loop never invokes the delegate again.
/// </summary>
/// <remarks>
/// The engine itself is alphabet-agnostic: any mapping that fits each
/// <see cref="char"/> into a single <see cref="byte"/> bucket is valid.
/// The <see cref="AsciiCaseSensitive"/> and <see cref="AsciiCaseInsensitive"/>
/// statics are convenience instances wired with <see cref="AsciiMappers"/>;
/// for non-ASCII workloads, supply your own mapper via the constructor.
/// </remarks>
public sealed class MyersBitParallel64
{
    /// <summary>
    /// Pre-built engine using <see cref="AsciiMappers.CaseSensitive"/>:
    /// every byte value preserved verbatim, so case differences count.
    /// </summary>
    public static readonly MyersBitParallel64 AsciiCaseSensitive = new MyersBitParallel64(AsciiMappers.CaseSensitive);

    /// <summary>
    /// Pre-built engine using <see cref="AsciiMappers.CaseInsensitive"/>:
    /// ASCII <c>A</c>–<c>Z</c> folded to <c>a</c>–<c>z</c>; everything else
    /// preserved verbatim.
    /// </summary>
    public static readonly MyersBitParallel64 AsciiCaseInsensitive = new MyersBitParallel64(AsciiMappers.CaseInsensitive);


    /// <summary>
    /// Maximum number of pattern characters that can fit into the single
    /// <see cref="ulong"/> bit-vector used by this engine.
    /// </summary>
    public const int MaxPatternLength = 64;

    private readonly byte[] _map;


    /// <summary>
    /// Construct an engine with a prebuilt 256-entry lookup table
    /// </summary>
    public MyersBitParallel64(byte[] map)
    {
        if (map.Length != 256)
        {
            throw new ArgumentException("Map must contain 256 entries", nameof(map));
        }
        _map = map;
    }

    /// <summary>
    /// Construct an engine that builds its 256-entry lookup table by
    /// invoking <paramref name="charMapper"/> once per byte value.
    /// </summary>
    public MyersBitParallel64(Func<char, byte> charMapper)
    {
        if (charMapper == null) throw new ArgumentNullException(nameof(charMapper));
        _map = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            _map[i] = charMapper((char)i);
        }
    }

    /// <summary>
    /// Build a reusable <see cref="MyersPattern64"/> handle for
    /// <paramref name="pattern"/>. The caller owns the returned struct and
    /// must <see cref="MyersPattern64.Dispose"/> it when finished.
    /// </summary>
    public MyersPattern64 Prepare(string pattern)
    {
        int m = pattern.Length;
        if (m > MaxPatternLength)
        {
            throw new ArgumentException(
                $"Pattern length {m} exceeds the {MaxPatternLength}-symbol limit of {nameof(MyersBitParallel64)}.",
                nameof(pattern));
        }

        if (m == 0)
        {
            return new MyersPattern64(null, 0, 0UL, 0UL, 0UL, 0);
        }

        // 256 slots so any byte value the user-supplied mapper might emit
        // can be indexed directly without further bookkeeping.
        ulong[] masks = ArrayPool<ulong>.Shared.Rent(256);
        Array.Clear(masks, 0, 256);

        ulong charMask = 0UL;
        ref byte mapRef = ref ArrayHelpers.GetArrayDataReference(_map);
        for (int i = 0; i < m; i++)
        {
            byte idx = Unsafe.Add(ref mapRef, (byte)pattern[i]);
            masks[idx] |= 1UL << i;
            // Collapse the 8-bit mapped value to a 6-bit char-mask bit.
            // Different mapped values can collide here; the result is still
            // a correct (though possibly less-selective) pruning filter.
            charMask |= 1UL << (idx & 63);
        }

        // Avoid (1UL << 64) which is undefined in C#; saturate at MaxValue.
        ulong maskAll = m == 64 ? ulong.MaxValue : (1UL << m) - 1UL;
        ulong lastBitMask = 1UL << (m - 1);

        return new MyersPattern64(masks, m, lastBitMask, maskAll, charMask, Bits.PopCount(charMask));
    }

    /// <summary>
    /// Build the 64-bit character occurrence mask for <paramref name="s"/>
    /// using this engine's mapper. Suitable for passing to
    /// <see cref="Distance(in MyersPattern64, string, int, ulong)"/>
    /// as the <c>requiredCharMask</c> argument when filtering candidates
    /// that must contain every symbol in a reference string.
    /// </summary>
    /// <remarks>
    /// Mapped byte values are folded into a 6-bit slot via <c>value &amp; 63</c>,
    /// so distinct mapped bytes that share their low 6 bits collide. The
    /// resulting filter is conservative (it never falsely rejects a valid
    /// match) but may be less selective for mappers that emit values above 63.
    /// </remarks>
    public ulong BuildCharMask(string s)
    {
        if (s is null) throw new ArgumentNullException(nameof(s));
        return BuildCharMaskCore(s);
    }

    /// <summary>
    /// Build the 64-bit character occurrence mask from only the digit characters in
    /// <paramref name="s"/> using this engine's mapper. Separate from BuildCharMask
    /// so you can generate the digit only char mask without allocating a new string
    /// with only digits
    /// </summary>
    public ulong BuildDigitCharMask(string s)
    {
        if (s is null) throw new ArgumentNullException(nameof(s));
        int n = s.Length;
        if (n == 0)
        {
            return 0UL;
        }

        ulong mask = 0UL;

        ref byte mapRef = ref ArrayHelpers.GetArrayDataReference(_map);
        ref char sRef = ref MemoryMarshal.GetReference(s.AsSpan());

        for (int i = 0; i < n; i++)
        {
            char c = Unsafe.Add(ref sRef, i);

            if ((uint)(c - '0') > 9)
            {
                continue;
            }

            byte idx = Unsafe.Add(ref mapRef, (byte)c);
            mask |= 1UL << (idx & 63);
        }

        return mask;
    }

    /// <summary>
    /// Compute the Levenshtein distance between <paramref name="a"/> and
    /// <paramref name="b"/>, preparing and disposing a transient pattern
    /// for <paramref name="a"/>. Returns <see cref="int.MaxValue"/> when
    /// the distance is known to exceed <paramref name="maxDist"/>.
    /// </summary>
    public int Distance(string a, string b, int maxDist = int.MaxValue, ulong requiredCharMask = 0UL)
    {
        using MyersPattern64 pat = Prepare(a);
        return Distance(in pat, b, maxDist, requiredCharMask);
    }

    /// <summary>
    /// Compute the exact Levenshtein distance between <paramref name="a"/>
    /// and <paramref name="b"/>, preparing and disposing a transient
    /// pattern for <paramref name="a"/> and running the unbounded kernel.
    /// </summary>
    public int Distance(string a, string b)
    {
        using MyersPattern64 pat = Prepare(a);
        return Distance(in pat, b);
    }

    /// <summary>
    /// Compute exact distance for a single pair, trimming equal mapped symbols from both
    /// ends before preparing the pattern. Useful when the inputs often share a spelling.
    /// </summary>
    public int DistanceWithCommonAffixes(string pattern, string candidate)
    {
        int m = pattern.Length;
        if (m > MaxPatternLength)
            throw new ArgumentException($"Pattern length {m} exceeds the {MaxPatternLength}-symbol limit of {nameof(MyersBitParallel64)}.", nameof(pattern));
        int n = candidate.Length;
        int start = 0;
        ref byte map = ref ArrayHelpers.GetArrayDataReference(_map);
        while (start < m && start < n &&
               Unsafe.Add(ref map, (byte)pattern[start]) == Unsafe.Add(ref map, (byte)candidate[start]))
            start++;
        while (m > start && n > start &&
               Unsafe.Add(ref map, (byte)pattern[m - 1]) == Unsafe.Add(ref map, (byte)candidate[n - 1]))
        {
            m--;
            n--;
        }
        m -= start;
        n -= start;
        if (m == 0 || n == 0) return m + n;
        if (m == 1 && n == 1) return 1;
        return DistanceOfUnmatchedMiddle(pattern.AsSpan(start, m), candidate.AsSpan(start, n));
    }

    private int DistanceOfUnmatchedMiddle(ReadOnlySpan<char> pattern, ReadOnlySpan<char> candidate)
    {
        // Allocate scratch space only when trimming leaves a nontrivial comparison.
        Span<ulong> masks = stackalloc ulong[256];
        masks.Clear();
        ref byte map = ref ArrayHelpers.GetArrayDataReference(_map);
        for (int i = 0; i < pattern.Length; i++)
            masks[Unsafe.Add(ref map, (byte)pattern[i])] |= 1UL << i;

        return UnboundedKernel(ref MemoryMarshal.GetReference(masks), ulong.MaxValue >> (64 - pattern.Length), candidate);
    }

    /// <summary>
    /// Compute the Levenshtein distance between an already-prepared
    /// <paramref name="pattern"/> and <paramref name="candidate"/>.
    /// Returns <see cref="int.MaxValue"/> when the distance is known to
    /// exceed <paramref name="maxDist"/>, optionally short-circuiting via
    /// the <paramref name="requiredCharMask"/> filter.
    /// </summary>
    public int Distance(
        in MyersPattern64 pattern,
        string candidate,
        int maxDist = int.MaxValue,
        ulong requiredCharMask = 0UL)
    {
        int m = pattern.Length;
        int n = candidate.Length;
        if ((m > n ? m - n : n - m) > maxDist) return int.MaxValue;
        if (m == 0) return n;
        if (n == 0) return m;
        if (maxDist == int.MaxValue && requiredCharMask == 0UL)
            return UnboundedKernel(ref ArrayHelpers.GetArrayDataReference(pattern.Masks!), pattern.MaskAll, candidate);

        return DistanceAfterMask(in pattern, candidate, BuildCharMaskCore(candidate), maxDist, requiredCharMask);
    }

    /// <summary>
    /// Compute bounded distance using a previously computed candidate mask. Pass the value
    /// returned by this engine's <see cref="BuildCharMask"/> for the entire candidate.
    /// The optional required mask still specifies the symbols an accepted candidate must contain.
    /// </summary>
    public int DistanceWithCandidateMask(in MyersPattern64 pattern, string candidate,
        ulong candidateCharMask, int maxDist, ulong requiredCharMask = 0UL)
    {
        int m = pattern.Length;
        int n = candidate.Length;
        if ((m > n ? m - n : n - m) > maxDist) return int.MaxValue;
        if (m == 0) return n;
        if (n == 0) return m;
        if (maxDist == int.MaxValue && requiredCharMask == 0UL)
            return UnboundedKernel(ref ArrayHelpers.GetArrayDataReference(pattern.Masks!), pattern.MaskAll, candidate);

        return DistanceAfterMask(in pattern, candidate, candidateCharMask, maxDist, requiredCharMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int DistanceAfterMask(in MyersPattern64 pattern, string candidate, ulong candidateCharMask, int maxDist, ulong requiredCharMask)
    {
        if ((candidateCharMask & requiredCharMask) != requiredCharMask)
            return int.MaxValue;

        // Each missing pattern symbol needs a deletion or substitution,
        // in addition to any insertions needed to reach the candidate length.
        int overlap = Bits.PopCount(candidateCharMask & pattern.CharMask);
        int missing = pattern.UniqueCharCount - overlap;
        if (missing > maxDist - Math.Max(candidate.Length - pattern.Length, 0))
            return int.MaxValue;

        return BoundedKernel(in pattern, candidate, maxDist);
    }

    /// <summary>
    /// Compute the exact Levenshtein distance between an already-prepared
    /// <paramref name="pattern"/> and <paramref name="candidate"/> using
    /// the unbounded kernel.
    /// </summary>
    public int Distance(in MyersPattern64 pattern, string candidate)
    {
        int m = pattern.Length;
        int n = candidate.Length;

        if (m == 0) return n;
        if (n == 0) return m;

        return UnboundedKernel(ref ArrayHelpers.GetArrayDataReference(pattern.Masks!), pattern.MaskAll, candidate);
    }

    /// <summary>
    /// Compute distance and similarity ratio between <paramref name="a"/>
    /// and <paramref name="b"/>, preparing and disposing a transient
    /// pattern for <paramref name="a"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a finite Levenshtein distance <c>d</c>, the returned
    /// <see cref="SimilarityRatio.Ratio"/> is <c>1 - d / max(|a|, |b|)</c>, or <c>1</c> when both
    /// strings are empty.
    /// </para>
    /// <para>
    /// When <see cref="Distance(string, string, int, ulong)"/> would return
    /// <see cref="int.MaxValue"/> (over <paramref name="maxDist"/>, failed
    /// <paramref name="requiredCharMask"/> / alphabet overlap pruning, etc.), the returned
    /// <see cref="SimilarityRatio.Distance"/> is <see cref="int.MaxValue"/> and
    /// <see cref="SimilarityRatio.Ratio"/> is <c>0</c>. That ratio is a convention for “no
    /// comparable similarity” in <c>[0, 1]</c>, not <c>1 - int.MaxValue / maxLen</c>.
    /// </para>
    /// </remarks>
    public SimilarityRatio SimilarityRatio(string a, string b, int maxDist = int.MaxValue, ulong requiredCharMask = 0UL)
    {
        using MyersPattern64 pat = Prepare(a);
        int distance = Distance(in pat, b, maxDist, requiredCharMask);
        return BuildRatio(distance, a.Length, b.Length);
    }

    /// <summary>
    /// Compute distance and similarity ratio between <paramref name="a"/>
    /// and <paramref name="b"/>, preparing and disposing a transient
    /// pattern for <paramref name="a"/>. Runs the unbounded kernel for
    /// callers that do not need maxDist or required-character filtering.
    /// </summary>
    public SimilarityRatio SimilarityRatio(string a, string b)
    {
        using MyersPattern64 pat = Prepare(a);
        int distance = Distance(in pat, b);
        return BuildRatio(distance, a.Length, b.Length);
    }

    /// <summary>
    /// Compute distance and similarity ratio between an already-prepared
    /// <paramref name="pattern"/> and <paramref name="candidate"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a finite Levenshtein distance <c>d</c>, the returned
    /// <see cref="SimilarityRatio.Ratio"/> is <c>1 - d / max(|pattern|, |candidate|)</c>, or <c>1</c>
    /// when both lengths are zero.
    /// </para>
    /// <para>
    /// When <see cref="Distance(in MyersPattern64, string, int, ulong)"/> would return
    /// <see cref="int.MaxValue"/> (over <paramref name="maxDist"/>, failed
    /// <paramref name="requiredCharMask"/> / alphabet overlap pruning, etc.), the returned
    /// <see cref="SimilarityRatio.Distance"/> is <see cref="int.MaxValue"/> and
    /// <see cref="SimilarityRatio.Ratio"/> is <c>0</c>. That ratio is a convention for “no
    /// comparable similarity” in <c>[0, 1]</c>, not <c>1 - int.MaxValue / maxLen</c>.
    /// </para>
    /// </remarks>
    public SimilarityRatio SimilarityRatio(in MyersPattern64 pattern, string candidate, int maxDist = int.MaxValue, ulong requiredCharMask = 0UL)
    {
        int distance = Distance(in pattern, candidate, maxDist, requiredCharMask);
        return BuildRatio(distance, pattern.Length, candidate.Length);
    }

    /// <summary>
    /// Compute distance and similarity ratio between an already-prepared
    /// <paramref name="pattern"/> and <paramref name="candidate"/>. Runs
    /// the unbounded kernel for callers that do not need maxDist or
    /// required-character filtering.
    /// </summary>
    public SimilarityRatio SimilarityRatio(in MyersPattern64 pattern, string candidate)
    {
        int distance = Distance(in pattern, candidate);
        return BuildRatio(distance, pattern.Length, candidate.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimilarityRatio BuildRatio(int distance, int aLen, int bLen)
    {
        if (distance == int.MaxValue)
        {
            return new SimilarityRatio(int.MaxValue, 0);
        }
        int maxLen = aLen >= bLen ? aLen : bLen;
        double ratio = maxLen == 0 ? 1.0 : 1.0 - ((double)distance / maxLen);
        return new SimilarityRatio(distance, ratio);
    }

    private ulong BuildCharMaskCore(string s)
    {
        int n = s.Length;
        if (n == 0)
        {
            return 0UL;
        }

        ulong mask = 0UL;
        ref byte mapRef = ref ArrayHelpers.GetArrayDataReference(_map);
        ref char sRef = ref MemoryMarshal.GetReference(s.AsSpan());
        for (int i = 0; i < n; i++)
        {
            byte idx = Unsafe.Add(ref mapRef, (byte)Unsafe.Add(ref sRef, i));
            mask |= 1UL << (idx & 63);
        }
        return mask;
    }

    private int BoundedKernel(in MyersPattern64 pattern, string candidate, int maxDist)
    {
        int m = pattern.Length;
        int n = candidate.Length;

        ulong maskAll = pattern.MaskAll;
        ulong lastBitMask = pattern.LastBitMask;
        ulong VP = maskAll;
        ulong VN = 0UL;
        int score = m;

        ref ulong patternRef = ref ArrayHelpers.GetArrayDataReference(pattern.Masks!);
        ref byte mapRef = ref ArrayHelpers.GetArrayDataReference(_map);
        ref char candRef = ref MemoryMarshal.GetReference(candidate.AsSpan());

        for (int i = 0; i < n; i++)
        {
            char c = Unsafe.Add(ref candRef, i);
            byte idx = Unsafe.Add(ref mapRef, (byte)c);
            ulong PM = Unsafe.Add(ref patternRef, idx);

            ulong X = PM | VN;
            ulong D0 = (((X & VP) + VP) ^ VP) | X;
            ulong HN = VP & D0;
            ulong HP = VN | (~(VP | D0) & maskAll);

            X = (HP << 1) | 1UL;
            VN = X & D0;
            VP = (HN << 1) | (~(X | D0) & maskAll);

            if ((HP & lastBitMask) != 0)
            {
                score++;
            }
            else if ((HN & lastBitMask) != 0)
            {
                score--;
            }

            // Even if every remaining char decreases the score by 1, can
            // we still finish at <= maxDist? If not, the answer is "too far".
            int remaining = n - i - 1;
            if (score - remaining > maxDist)
            {
                return int.MaxValue;
            }
        }

        return score <= maxDist ? score : int.MaxValue;
    }

    private int UnboundedKernel(ref ulong patternRef, ulong maskAll, ReadOnlySpan<char> candidate)
    {
        int n = candidate.Length;

        ulong VP = maskAll;
        ulong VN = 0UL;

        ref byte mapRef = ref ArrayHelpers.GetArrayDataReference(_map);
        ref char candRef = ref MemoryMarshal.GetReference(candidate);

        for (int i = 0; i < n; i++)
        {
            char c = Unsafe.Add(ref candRef, i);
            byte idx = Unsafe.Add(ref mapRef, (byte)c);
            ulong PM = Unsafe.Add(ref patternRef, idx);

            ulong X = PM | VN;
            ulong D0 = (((X & VP) + VP) ^ VP) | X;
            ulong HN = VP & D0;
            ulong HP = VN | (~(VP | D0) & maskAll);

            X = (HP << 1) | 1UL;
            VN = X & D0;
            VP = (HN << 1) | (~(X | D0) & maskAll);
        }

        // The final column starts at n. VP and VN mark its +1 and -1 steps.
        return n + (Bits.PopCount(VP & maskAll) - Bits.PopCount(VN & maskAll));
    }
}

/// <summary>
/// Reusable, prepared pattern handle produced by
/// <see cref="MyersBitParallel64.Prepare(string)"/>. Holds an
/// <see cref="ArrayPool{T}"/>-rented bit-mask table that callers must
/// release via <see cref="Dispose"/>.
/// </summary>
public readonly struct MyersPattern64 : IDisposable
{
    /// <summary>
    /// Bit-mask table indexed by mapped symbol value: <c>Masks[s]</c> is the
    /// bitmap of pattern positions at which symbol <c>s</c> appears. Sized
    /// to 256 entries so any byte from the engine's lookup table indexes it
    /// directly.
    /// </summary>
    internal readonly ulong[]? Masks;
    internal readonly ulong LastBitMask;
    internal readonly ulong MaskAll;

    /// <summary>
    /// Length of the pattern in <see cref="char"/> units, in the range
    /// <c>[0, <see cref="MyersBitParallel64.MaxPatternLength"/>]</c>.
    /// </summary>
    public readonly int Length;

    /// <summary>
    /// 64-bit "alphabet" mask of every mapped symbol that occurs in the
    /// pattern. Each pattern symbol contributes a bit at position
    /// <c>(mapped &amp; 63)</c>. Useful as a hint to
    /// <see cref="MyersBitParallel64.Distance(in MyersPattern64, string, int, ulong)"/>'s
    /// <c>requiredCharMask</c> parameter for callers that want to
    /// short-circuit candidates missing pattern symbols.
    /// </summary>
    public readonly ulong CharMask;

    /// <summary>
    /// Number of distinct bits set in <see cref="CharMask"/>. Used by the
    /// engine to bound the minimum number of edits implied by the
    /// candidate's missing pattern symbols.
    /// </summary>
    public readonly int UniqueCharCount;

    internal MyersPattern64(
        ulong[]? masks,
        int length,
        ulong lastBitMask,
        ulong maskAll,
        ulong charMask,
        int uniqueCharCount)
    {
        Masks = masks;
        Length = length;
        LastBitMask = lastBitMask;
        MaskAll = maskAll;
        CharMask = charMask;
        UniqueCharCount = uniqueCharCount;
    }

    /// <summary>
    /// Return the rented bit-mask buffer to the shared pool. Calling this
    /// more than once on the same value returns the buffer twice and is
    /// the caller's responsibility to avoid.
    /// </summary>
    public void Dispose()
    {
        if (Masks != null)
        {
            ArrayPool<ulong>.Shared.Return(Masks, clearArray: false);
        }
    }
}
