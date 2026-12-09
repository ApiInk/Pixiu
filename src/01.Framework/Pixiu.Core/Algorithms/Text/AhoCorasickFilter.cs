using System.Buffers;
using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Text;

/// <summary>
/// 敏感词过滤引擎的文本归一化与绕过防御配置选项。
/// </summary>
public sealed class SensitiveWordOptions
{
    /// <summary>默认配置（忽略 ASCII 大小写、全角转半角、跳过常见符号/空白干扰符）。</summary>
    public static SensitiveWordOptions Default { get; } = new();

    /// <summary>是否忽略大小写（默认 <see langword="true"/>）。</summary>
    public bool IgnoreCase { get; init; } = true;

    /// <summary>是否将全角 ASCII 字符与全角空格归一化为半角（默认 <see langword="true"/>）。</summary>
    public bool NormalizeFullWidth { get; init; } = true;

    /// <summary>
    /// 扫描时忽略的干扰字符集合（用于拦截如 <c>"敏*感_词"</c>、<c>"外 挂"</c> 等插符号绕过手段）；
    /// 设为 <see langword="null"/> 或空字符串表示禁用跳过干扰符。
    /// </summary>
    public string? NoiseCharacters { get; init; } = " \t\r\n*_-~·.。，,!！?？@#%^&+=|/\\:;\"'`()[]{}<>【】《》\u200B\u200C\u200D\uFEFF";
}

/// <summary>
/// 敏感词命中区间记录（指向原始输入文本中的准确字符偏移与长度，已包含夹杂的干扰符范围）。
/// </summary>
/// <param name="StartIndex">命中区间在原始输入文本中的起始索引。</param>
/// <param name="Length">命中区间在原始输入文本中的覆盖长度。</param>
/// <param name="WordId">命中的敏感词在构建词库中的唯一编号。</param>
public readonly record struct SensitiveMatch(int StartIndex, int Length, int WordId);

/// <summary>
/// 基于 Aho-Corasick（AC）多模式自动机的高性能敏感词/违禁词过滤引擎。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>扫描复杂度严格为 <c>O(L)</c>（与文本长度线性相关，完全不受词库规模影响，数万条词库依然亚微秒级判定）。</item>
///   <item>支持大小写折叠、全半角归一化以及插符号绕过防线（通过映射数组精准回溯原始字符区间进行打码）。</item>
///   <item>构建完成后内部状态完全只读不可变，支持多线程零锁并发扫描，可直接存入 <c>ConfigSnapshotStore</c> 实现词库原子热更新。</item>
///   <item>在无命中（聊天绝大多数正常文本）路径上 <see cref="Replace"/> 直接返回原字符串引用，零堆分配。</item>
/// </list>
/// </remarks>
public sealed class AhoCorasickFilter
{
    private struct TrieNode
    {
        public Dictionary<char, int>? Transitions;
        public int Fail;
        public int MatchLength;      // 若本节点为某词结尾，记录其归一化字符长度（0 表示非终点）
        public int MatchWordId;      // 本节点对应的词库 ID
        public int DictSuffixLink;   // 压缩输出链（Dictionary Suffix Link），加速短子词枚举
    }

    private readonly TrieNode[] _nodes;
    private readonly bool _ignoreCase;
    private readonly bool _normalizeFullWidth;
    private readonly HashSet<char>? _noiseChars;

    /// <summary>已编译进自动机的有效敏感词数量。</summary>
    public int WordCount { get; }

    /// <summary>自动机内部 Trie 状态节点总数。</summary>
    public int StateCount => _nodes.Length;

    private AhoCorasickFilter(
        TrieNode[] nodes,
        int wordCount,
        bool ignoreCase,
        bool normalizeFullWidth,
        HashSet<char>? noiseChars)
    {
        _nodes = nodes;
        WordCount = wordCount;
        _ignoreCase = ignoreCase;
        _normalizeFullWidth = normalizeFullWidth;
        _noiseChars = noiseChars;
    }

    /// <summary>
    /// 从敏感词集合编译构建不可变 AC 自动机快照。
    /// </summary>
    /// <param name="words">敏感词列表（空串与全干扰符词条会被自动跳过）。</param>
    /// <param name="options">归一化与干扰符配置（为空时使用 <see cref="SensitiveWordOptions.Default"/>）。</param>
    /// <returns>构建完成、可跨线程无锁共享的敏感词过滤器。</returns>
    public static AhoCorasickFilter Build(IEnumerable<string> words, SensitiveWordOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(words);
        options ??= SensitiveWordOptions.Default;

        HashSet<char>? noiseSet = null;
        if (!string.IsNullOrEmpty(options.NoiseCharacters))
        {
            noiseSet = new HashSet<char>(options.NoiseCharacters.Length);
            foreach (var ch in options.NoiseCharacters)
            {
                noiseSet.Add(NormalizeChar(ch, options.IgnoreCase, options.NormalizeFullWidth));
            }
        }

        var nodes = new List<TrieNode>(1024) { new TrieNode { Fail = 0, DictSuffixLink = -1 } };
        var wordCount = 0;

        // 1. 构建 Trie 树（对词条执行与扫描一致的归一化与去噪）
        foreach (var rawWord in words)
        {
            if (string.IsNullOrEmpty(rawWord)) continue;

            var curr = 0;
            var cleanLen = 0;
            for (var i = 0; i < rawWord.Length; i++)
            {
                var c = NormalizeChar(rawWord[i], options.IgnoreCase, options.NormalizeFullWidth);
                if (noiseSet is not null && noiseSet.Contains(c)) continue;

                var node = nodes[curr];
                node.Transitions ??= new Dictionary<char, int>(4);
                if (!node.Transitions.TryGetValue(c, out var next))
                {
                    next = nodes.Count;
                    node.Transitions[c] = next;
                    nodes[curr] = node;
                    nodes.Add(new TrieNode { Fail = 0, DictSuffixLink = -1 });
                }
                else
                {
                    nodes[curr] = node;
                }

                curr = next;
                cleanLen++;
            }

            if (cleanLen > 0)
            {
                var endNode = nodes[curr];
                if (endNode.MatchLength == 0)
                {
                    endNode.MatchLength = cleanLen;
                    endNode.MatchWordId = wordCount++;
                    nodes[curr] = endNode;
                }
            }
        }

        // 2. BFS 构建失配指针（Failure Link）与字典后缀链（Dictionary Suffix Link）
        var arr = nodes.ToArray();
        var queue = new Queue<int>(Math.Min(arr.Length, 1024));

        if (arr[0].Transitions is { } rootTrans)
        {
            foreach (var child in rootTrans.Values)
            {
                arr[child].Fail = 0;
                arr[child].DictSuffixLink = -1;
                queue.Enqueue(child);
            }
        }

        while (queue.Count > 0)
        {
            var u = queue.Dequeue();
            var trans = arr[u].Transitions;
            if (trans is null) continue;

            foreach (var (ch, v) in trans)
            {
                var f = arr[u].Fail;
                while (f != 0 && (arr[f].Transitions is null || !arr[f].Transitions!.ContainsKey(ch)))
                {
                    f = arr[f].Fail;
                }

                var failTarget = (arr[f].Transitions is not null && arr[f].Transitions!.TryGetValue(ch, out var nextF))
                    ? nextF
                    : 0;

                arr[v].Fail = failTarget;
                arr[v].DictSuffixLink = arr[failTarget].MatchLength > 0
                    ? failTarget
                    : arr[failTarget].DictSuffixLink;

                queue.Enqueue(v);
            }
        }

        return new AhoCorasickFilter(arr, wordCount, options.IgnoreCase, options.NormalizeFullWidth, noiseSet);
    }

    /// <summary>
    /// 快速判断输入文本是否包含任意敏感词（首次命中即短路返回，零堆分配），常用于角色起名、公会名校验。
    /// </summary>
    public bool ContainsAny(ReadOnlySpan<char> text)
    {
        if (WordCount == 0 || text.IsEmpty) return false;

        var state = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = NormalizeChar(text[i], _ignoreCase, _normalizeFullWidth);
            if (_noiseChars is not null && _noiseChars.Contains(c)) continue;

            state = StepState(state, c);
            if (_nodes[state].MatchLength > 0 || _nodes[state].DictSuffixLink >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 扫描文本并将所有命中的原始字符区间写入目标切片（对短文本 &lt;= 512 字符完全零堆分配）。
    /// </summary>
    /// <param name="text">待扫描文本。</param>
    /// <param name="destination">接收命中区间的目标切片；装满后停止追加并返回已写入数量。</param>
    /// <returns>实际写入的命中数量。</returns>
    public int FindAll(ReadOnlySpan<char> text, Span<SensitiveMatch> destination)
    {
        if (WordCount == 0 || text.IsEmpty || destination.IsEmpty) return 0;

        int[]? rentedMap = null;
        Span<int> cleanToOrig = text.Length <= 512
            ? stackalloc int[512]
            : (rentedMap = ArrayPool<int>.Shared.Rent(text.Length));

        try
        {
            var cleanCount = 0;
            var state = 0;
            var found = 0;

            for (var i = 0; i < text.Length; i++)
            {
                var c = NormalizeChar(text[i], _ignoreCase, _normalizeFullWidth);
                if (_noiseChars is not null && _noiseChars.Contains(c)) continue;

                cleanToOrig[cleanCount] = i;
                state = StepState(state, c);

                // 沿本节点 + 压缩后缀链输出所有在此位置结束的命中词
                var outState = _nodes[state].MatchLength > 0 ? state : _nodes[state].DictSuffixLink;
                while (outState >= 0)
                {
                    var matchLen = _nodes[outState].MatchLength;
                    var origStart = cleanToOrig[cleanCount - matchLen + 1];
                    var origLen = i - origStart + 1;

                    destination[found++] = new SensitiveMatch(origStart, origLen, _nodes[outState].MatchWordId);
                    if (found >= destination.Length) return found;

                    outState = _nodes[outState].DictSuffixLink;
                }

                cleanCount++;
            }

            return found;
        }
        finally
        {
            if (rentedMap is not null)
            {
                ArrayPool<int>.Shared.Return(rentedMap);
            }
        }
    }

    /// <summary>
    /// 将输入文本中所有命中敏感词的原始区间（含夹杂干扰符）替换为掩码字符（默认 <c>'*'</c>）。
    /// 若文本完全干净，直接返回原始 <paramref name="text"/> 引用（零字符串分配）。
    /// </summary>
    public string Replace(string text, char mask = '*')
    {
        if (WordCount == 0 || string.IsNullOrEmpty(text)) return text;

        var span = text.AsSpan();
        int[]? rentedMap = null;
        Span<int> cleanToOrig = span.Length <= 512
            ? stackalloc int[512]
            : (rentedMap = ArrayPool<int>.Shared.Rent(span.Length));

        char[]? outputChars = null;

        try
        {
            var cleanCount = 0;
            var state = 0;

            for (var i = 0; i < span.Length; i++)
            {
                var c = NormalizeChar(span[i], _ignoreCase, _normalizeFullWidth);
                if (_noiseChars is not null && _noiseChars.Contains(c)) continue;

                cleanToOrig[cleanCount] = i;
                state = StepState(state, c);

                // 若此位置存在多个后缀命中，取最长覆盖区间一次性打码
                var maxCleanLen = _nodes[state].MatchLength;
                var link = _nodes[state].DictSuffixLink;
                while (link >= 0)
                {
                    if (_nodes[link].MatchLength > maxCleanLen)
                    {
                        maxCleanLen = _nodes[link].MatchLength;
                    }
                    link = _nodes[link].DictSuffixLink;
                }

                if (maxCleanLen > 0)
                {
                    if (outputChars is null)
                    {
                        outputChars = ArrayPool<char>.Shared.Rent(span.Length);
                        span.CopyTo(outputChars);
                    }

                    var origStart = cleanToOrig[cleanCount - maxCleanLen + 1];
                    outputChars.AsSpan(origStart, i - origStart + 1).Fill(mask);
                }

                cleanCount++;
            }

            return outputChars is null ? text : new string(outputChars, 0, span.Length);
        }
        finally
        {
            if (outputChars is not null)
            {
                ArrayPool<char>.Shared.Return(outputChars);
            }
            if (rentedMap is not null)
            {
                ArrayPool<int>.Shared.Return(rentedMap);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int StepState(int state, char c)
    {
        while (state != 0 && (_nodes[state].Transitions is null || !_nodes[state].Transitions!.ContainsKey(c)))
        {
            state = _nodes[state].Fail;
        }

        if (_nodes[state].Transitions is { } trans && trans.TryGetValue(c, out var next))
        {
            return next;
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char NormalizeChar(char c, bool ignoreCase, bool normalizeFullWidth)
    {
        if (normalizeFullWidth)
        {
            if (c == '\u3000')
            {
                c = ' ';
            }
            else if (c is >= '\uFF01' and <= '\uFF5E')
            {
                c = (char)(c - 0xFEE0);
            }
        }

        if (ignoreCase && c is >= 'A' and <= 'Z')
        {
            c = (char)(c + 32);
        }

        return c;
    }
}
