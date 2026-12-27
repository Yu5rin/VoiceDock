namespace VoiceDock.Services.Haas;

/// <summary>
/// 前もって伝える言葉を、認識中に出やすくするための木。言葉をたどっている間は点を足し、途中で外れたら足した分を戻す。
/// Haas-ASR（Third Intelligence、Apache License 2.0）の ondevice/onnx/boosting.py を C# に書き直したもの。
/// </summary>
public sealed class HaasBoostingTree
{
    public const int Root = 0;

    private sealed class Node
    {
        public double TokenScore, NodeScore;
        public bool IsEnd;
        public int Fail;
        public readonly Dictionary<int, int> Children = new();
    }

    /// <summary>ある状態から、次の番号ごとに足す点と、その後の状態。載っていない番号は Default 点で、最初に戻る。</summary>
    public sealed record Step(float Default, Dictionary<int, (float Score, int Next)> Tokens);

    private readonly List<Node> _nodes = new() { new Node() };
    private readonly Dictionary<int, Step> _steps = new();
    private readonly double _alpha;

    public HaasBoostingTree(HaasVocabulary vocabulary, HaasTextEncoder encoder)
        : this(vocabulary.Spellings.SelectMany(encoder.WordForms), vocabulary.Alpha) { }

    public HaasBoostingTree(IEnumerable<IReadOnlyList<int>> sequences, double alpha)
    {
        _alpha = alpha;
        foreach (var tokens in sequences) Add(tokens);

        var queue = new Queue<int>(_nodes[Root].Children.Values);
        while (queue.TryDequeue(out int current))
        {
            foreach (var (token, child) in _nodes[current].Children)
            {
                // 途中で外れたときに続きから試せる、いちばん長い別の言葉の途中
                int fail = _nodes[current].Fail;
                while (fail != Root && !_nodes[fail].Children.ContainsKey(token)) fail = _nodes[fail].Fail;
                _nodes[child].Fail = _nodes[fail].Children.GetValueOrDefault(token, Root);
                queue.Enqueue(child);
            }
        }
    }

    private void Add(IReadOnlyList<int> tokens)
    {
        int node = Root;
        for (int i = 0; i < tokens.Count; i++)
        {
            bool last = i == tokens.Count - 1;
            if (_nodes[node].Children.TryGetValue(tokens[i], out int child))
            {
                _nodes[child].TokenScore = Math.Max(1.0, _nodes[child].TokenScore);
                _nodes[child].NodeScore = _nodes[node].NodeScore + _nodes[child].TokenScore;
                _nodes[child].IsEnd |= last;
            }
            else
            {
                double score = i > 0 ? 0.5 + Math.Log(i + 1) : 1.0; // 言葉の奥ほど強くする
                child = _nodes.Count;
                _nodes.Add(new Node { TokenScore = score, NodeScore = _nodes[node].NodeScore + score, IsEnd = last });
                _nodes[node].Children[tokens[i]] = child;
            }
            node = child;
        }
    }

    public Step Advance(int state)
    {
        if (_steps.TryGetValue(state, out var step)) return step;

        var tokens = new Dictionary<int, (float, int)>();
        double backoff = 0;
        for (int s = state; ; s = _nodes[s].Fail)
        {
            foreach (var (token, child) in _nodes[s].Children)
                tokens.TryAdd(token, ((float)(_alpha * (backoff + _nodes[child].TokenScore)), child));
            if (s == Root) break;
            // 言い終えた言葉の点は、そのまま残す
            if (!_nodes[s].IsEnd) backoff += _nodes[_nodes[s].Fail].NodeScore - _nodes[s].NodeScore;
        }
        return _steps[state] = new Step((float)(_alpha * backoff), tokens);
    }
}
