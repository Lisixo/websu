using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace Realms;

public sealed class ChangeSet
{
    public readonly struct Move
    {
        public int From { get; }
        public int To { get; }

        public Move(int from, int to)
        {
            From = from;
            To = to;
        }
    }

    public int[] InsertedIndices { get; }
    public int[] ModifiedIndices { get; }
    public int[] NewModifiedIndices { get; }
    public int[] DeletedIndices { get; }
    public Move[] Moves { get; }
    public bool IsCleared { get; }

    public ChangeSet(
        int[]? insertedIndices = null,
        int[]? modifiedIndices = null,
        int[]? newModifiedIndices = null,
        int[]? deletedIndices = null,
        Move[]? moves = null,
        bool isCleared = false)
    {
        InsertedIndices = insertedIndices ?? Array.Empty<int>();
        ModifiedIndices = modifiedIndices ?? Array.Empty<int>();
        NewModifiedIndices = newModifiedIndices ?? Array.Empty<int>();
        DeletedIndices = deletedIndices ?? Array.Empty<int>();
        Moves = moves ?? Array.Empty<Move>();
        IsCleared = isCleared;
    }
}

public sealed class KeyPathsCollection : IEnumerable<string>
{
    private readonly string[] paths;

    public static KeyPathsCollection Shallow { get; } = new(["*"]);
    public static KeyPathsCollection Full { get; } = new([]);

    private KeyPathsCollection(string[] paths) => this.paths = paths;

    public static KeyPathsCollection Of(params string[] paths) => new(paths);
    public static implicit operator KeyPathsCollection(string[] paths) => new(paths);
    public static implicit operator KeyPathsCollection(List<string> paths) => new([.. paths]);

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)paths).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => paths.GetEnumerator();
}

public delegate void NotificationCallbackDelegate<in T>(IRealmCollection<T> sender, ChangeSet? changes);

public interface IRealmCollection<out T> : IReadOnlyList<T>, INotifyCollectionChanged, INotifyPropertyChanged
{
    bool IsValid { get; }
    bool IsFrozen { get; }
    Realm? Realm { get; }
    IDisposable SubscribeForNotifications(NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathsCollection = null);
    IRealmCollection<T> Freeze();
    int IndexOf(object? item);
}

internal sealed class ActionDisposable : IDisposable
{
    private Action? onDispose;
    public ActionDisposable(Action onDispose) => this.onDispose = onDispose;
    public void Dispose() => Interlocked.Exchange(ref onDispose, null)?.Invoke();
}

internal interface IRealmQueryBase
{
    IQueryable MaterializeBaseAsQueryable();
}

internal sealed class RealmQueryReplacingVisitor : ExpressionVisitor
{
    protected override Expression VisitConstant(ConstantExpression node)
        => node.Value is IRealmQueryBase rq
            ? Expression.Constant(rq.MaterializeBaseAsQueryable())
            : base.VisitConstant(node);
}

internal sealed class RealmQuery<T> : IOrderedQueryable<T>, IRealmCollection<T>, IRealmCollectionBase, IRealmQueryBase
{
    private readonly RealmDatabase database;
    private readonly Realm ownerRealm;
    private readonly Func<IEnumerable<T>> sourceFactory;
    private readonly List<(string Predicate, QueryArgument[] Args)> rqlFilters;
    private readonly Expression expression;
    private readonly RealmQueryProvider<T> provider;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public RealmQuery(
        RealmDatabase database,
        Realm ownerRealm,
        Func<IEnumerable<T>> sourceFactory,
        List<(string Predicate, QueryArgument[] Args)>? rqlFilters = null,
        Expression? expression = null)
    {
        this.database = database;
        this.ownerRealm = ownerRealm;
        this.sourceFactory = sourceFactory;
        this.rqlFilters = rqlFilters ?? [];
        this.provider = new RealmQueryProvider<T>(this);
        this.expression = expression ?? Expression.Constant(this);
    }

    public Type ElementType => typeof(T);
    public Expression Expression => expression;
    public IQueryProvider Provider => provider;

    public bool IsValid => !ownerRealm.IsClosed;
    public bool IsFrozen => ownerRealm.IsFrozen;
    public Realm? Realm => ownerRealm;

    internal List<T> MaterializeBase()
    {
        var items = sourceFactory();
        if (rqlFilters.Count > 0)
        {
            items = items.Where(item =>
            {
                foreach (var (pred, args) in rqlFilters)
                {
                    if (!RqlEvaluator.Evaluate(item!, pred, args))
                        return false;
                }
                return true;
            });
        }
        return items.ToList();
    }

    public IQueryable MaterializeBaseAsQueryable() => MaterializeBase().AsQueryable();

    internal List<T> Materialize()
    {
        if (expression is MethodCallExpression)
        {
            var replaced = new RealmQueryReplacingVisitor().Visit(expression);
            var lambda = Expression.Lambda<Func<IEnumerable<T>>>(replaced);
            return lambda.Compile(preferInterpretation: true)().ToList();
        }
        return MaterializeBase();
    }

    internal RealmQuery<T> WithRqlFilter(string predicate, QueryArgument[] args)
    {
        if (expression is MethodCallExpression)
            return new RealmQuery<T>(database, ownerRealm, Materialize, [(predicate, args)]);

        var next = new List<(string, QueryArgument[])>(rqlFilters) { (predicate, args) };
        return new RealmQuery<T>(database, ownerRealm, sourceFactory, next);
    }

    public T this[int index] => Materialize()[index];
    public int Count => Materialize().Count;

    public IEnumerator<T> GetEnumerator() => Materialize().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int IndexOf(object? item)
    {
        if (item is not T t)
            return -1;
        return Materialize().IndexOf(t);
    }

    public IRealmCollection<T> Freeze()
    {
        var snapshot = Materialize();
        return new RealmQuery<T>(database, ownerRealm.Freeze(), () => snapshot);
    }

    public IDisposable SubscribeForNotifications(NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathsCollection = null)
    {
        return database.RegisterQuerySubscription(this, Materialize, typeof(T), callback);
    }

    internal void RaiseLocalNotification()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

internal sealed class RealmQueryProvider<TRoot> : IQueryProvider
{
    private readonly RealmQuery<TRoot> root;

    public RealmQueryProvider(RealmQuery<TRoot> root) => this.root = root;

    public IQueryable CreateQuery(Expression expression) => CreateQuery<TRoot>(expression);

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
    {
        if (typeof(TElement) == typeof(TRoot))
            return (IQueryable<TElement>)(object)new RealmQuery<TRoot>(root.Realm!.Database, root.Realm, root.MaterializeBase, null, expression);

        return Execute<IEnumerable<TElement>>(expression).AsQueryable();
    }

    public object? Execute(Expression expression)
    {
        var replaced = new RealmQueryReplacingVisitor().Visit(expression);
        return Expression.Lambda(replaced).Compile(preferInterpretation: true).DynamicInvoke();
    }

    public TResult Execute<TResult>(Expression expression)
    {
        var replaced = new RealmQueryReplacingVisitor().Visit(expression);
        return Expression.Lambda<Func<TResult>>(replaced).Compile(preferInterpretation: true)();
    }
}

public static class CollectionExtensions
{
    public static IRealmCollection<T> AsRealmCollection<T>(this IQueryable<T> query) where T : IRealmObjectBase?
    {
        if (query is IRealmCollection<T> rc)
            return rc;
        throw new InvalidOperationException("Query is not a Realm collection.");
    }

    public static IRealmCollection<T> AsRealmCollection<T>(this IList<T> list) where T : IRealmObjectBase?
    {
        if (list is IRealmCollection<T> rc)
            return rc;
        throw new InvalidOperationException("List is not a Realm collection.");
    }

    public static IQueryable<T> AsRealmQueryable<T>(this IList<T> list) where T : IRealmObjectBase?
        => list.AsQueryable();

    public static IDisposable SubscribeForNotifications<T>(this IQueryable<T> results, NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathsCollection = null)
    {
        if (results is IRealmCollection<T> rc)
            return rc.SubscribeForNotifications(callback, keyPathsCollection);
        return new ActionDisposable(() => { });
    }

    public static IDisposable SubscribeForNotifications<T>(this IList<T> list, NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathsCollection = null)
    {
        if (list is IRealmCollection<T> rc)
            return rc.SubscribeForNotifications(callback, keyPathsCollection);
        return new ActionDisposable(() => { });
    }

    public static void Move<T>(this IList<T> list, T item, int index)
    {
        int oldIdx = list.IndexOf(item);
        if (oldIdx >= 0)
            Move(list, oldIdx, index);
    }

    public static void Move<T>(this IList<T> list, int from, int to)
    {
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
    }

    public static IQueryable<T> Filter<T>(this IQueryable<T> query, string predicate, params QueryArgument[] arguments)
    {
        if (query is RealmQuery<T> rq)
            return rq.WithRqlFilter(predicate, arguments);

        return query.ToList().Where(item => RqlEvaluator.Evaluate(item!, predicate, arguments)).AsQueryable();
    }

    public static IQueryable<T> Filter<T>(this IList<T> list, string predicate, params QueryArgument[] arguments)
        => list.Where(item => RqlEvaluator.Evaluate(item!, predicate, arguments)).AsQueryable();

    public static void PopulateCollection<T>(this ICollection<T>? source, ICollection<T> target, bool update = true, bool skipDefaults = false)
    {
        if (source == null || ReferenceEquals(source, target))
            return;

        if (skipDefaults && source.Count == 0)
            return;

        target.Clear();
        foreach (var item in source)
            target.Add(item);
    }
}

internal static class RqlEvaluator
{
    public static bool Evaluate(object target, string predicate, QueryArgument[] args)
    {
        if (string.IsNullOrWhiteSpace(predicate))
            return true;

        var tokens = Tokenize(predicate);
        int idx = 0;
        return ParseOr(target, tokens, ref idx, args);
    }

    private enum TokenKind { Ident, Number, String, Param, Op, LParen, RParen, LBrace, RBrace, Comma, And, Or, Not, In, Contains, BeginsWith, EndsWith }
    private readonly record struct Token(TokenKind Kind, string Text, bool CaseInsensitive = false);

    private static List<Token> Tokenize(string s)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '(') { list.Add(new(TokenKind.LParen, "(")); i++; continue; }
            if (c == ')') { list.Add(new(TokenKind.RParen, ")")); i++; continue; }
            if (c == '{') { list.Add(new(TokenKind.LBrace, "{")); i++; continue; }
            if (c == '}') { list.Add(new(TokenKind.RBrace, "}")); i++; continue; }
            if (c == ',') { list.Add(new(TokenKind.Comma, ",")); i++; continue; }
            if (c == '&' && i + 1 < s.Length && s[i + 1] == '&') { list.Add(new(TokenKind.And, "&&")); i += 2; continue; }
            if (c == '|' && i + 1 < s.Length && s[i + 1] == '|') { list.Add(new(TokenKind.Or, "||")); i += 2; continue; }
            if ((c == '=' && i + 1 < s.Length && s[i + 1] == '=') ||
                (c == '!' && i + 1 < s.Length && s[i + 1] == '=') ||
                (c == '<' && i + 1 < s.Length && (s[i + 1] == '=' || s[i + 1] == '>')) ||
                (c == '>' && i + 1 < s.Length && s[i + 1] == '='))
            {
                list.Add(new(TokenKind.Op, s.Substring(i, 2)));
                i += 2;
                continue;
            }
            if (c == '=' || c == '<' || c == '>') { list.Add(new(TokenKind.Op, c.ToString())); i++; continue; }
            if (c == '!') { list.Add(new(TokenKind.Not, "!")); i++; continue; }
            if (c == '$' && i + 1 < s.Length && char.IsDigit(s[i + 1]))
            {
                int start = ++i;
                while (i < s.Length && char.IsDigit(s[i])) i++;
                list.Add(new(TokenKind.Param, s[start..i]));
                continue;
            }
            if (c == '"' || c == '\'')
            {
                char q = c;
                i++;
                int start = i;
                while (i < s.Length && s[i] != q)
                {
                    if (s[i] == '\\' && i + 1 < s.Length) i++;
                    i++;
                }
                string text = s[start..i];
                if (i < s.Length) i++;
                list.Add(new(TokenKind.String, text));
                continue;
            }
            if (char.IsDigit(c) || (c == '-' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                int start = i++;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                list.Add(new(TokenKind.Number, s[start..i]));
                continue;
            }
            if (char.IsLetter(c) || c == '_' || c == '@')
            {
                int start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '.' || s[i] == '@')) i++;
                string ident = s[start..i];
                bool ci = false;
                if (i + 3 <= s.Length && s.Substring(i, 3).Equals("[c]", StringComparison.OrdinalIgnoreCase))
                {
                    ci = true;
                    i += 3;
                }
                string upper = ident.ToUpperInvariant();
                list.Add(upper switch
                {
                    "AND" => new(TokenKind.And, ident),
                    "OR" => new(TokenKind.Or, ident),
                    "NOT" => new(TokenKind.Not, ident),
                    "IN" => new(TokenKind.In, ident),
                    "CONTAINS" => new(TokenKind.Contains, ident, ci),
                    "BEGINSWITH" => new(TokenKind.BeginsWith, ident, ci),
                    "ENDSWITH" => new(TokenKind.EndsWith, ident, ci),
                    _ => new(TokenKind.Ident, ident)
                });
                continue;
            }
            i++;
        }
        return list;
    }

    private static bool ParseOr(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        bool left = ParseAnd(target, tokens, ref idx, args);
        while (idx < tokens.Count && tokens[idx].Kind == TokenKind.Or)
        {
            idx++;
            bool right = ParseAnd(target, tokens, ref idx, args);
            left = left || right;
        }
        return left;
    }

    private static bool ParseAnd(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        bool left = ParseUnary(target, tokens, ref idx, args);
        while (idx < tokens.Count && tokens[idx].Kind == TokenKind.And)
        {
            idx++;
            bool right = ParseUnary(target, tokens, ref idx, args);
            left = left && right;
        }
        return left;
    }

    private static bool ParseUnary(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        if (idx < tokens.Count && tokens[idx].Kind == TokenKind.Not)
        {
            idx++;
            return !ParseUnary(target, tokens, ref idx, args);
        }
        if (idx < tokens.Count && tokens[idx].Kind == TokenKind.LParen)
        {
            idx++;
            bool inner = ParseOr(target, tokens, ref idx, args);
            if (idx < tokens.Count && tokens[idx].Kind == TokenKind.RParen) idx++;
            return inner;
        }
        return ParseComparison(target, tokens, ref idx, args);
    }

    private static bool ParseComparison(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        object? lhs = ReadValue(target, tokens, ref idx, args);
        if (idx >= tokens.Count)
            return ToBool(lhs);

        var tk = tokens[idx];
        if (tk.Kind == TokenKind.In)
        {
            idx++;
            var set = ReadSetValues(target, tokens, ref idx, args);
            return set.Any(v => ValuesEqual(lhs, v));
        }

        if (tk.Kind is TokenKind.Contains or TokenKind.BeginsWith or TokenKind.EndsWith)
        {
            idx++;
            object? rhs = ReadValue(target, tokens, ref idx, args);
            string ls = lhs?.ToString() ?? string.Empty;
            string rs = rhs?.ToString() ?? string.Empty;
            var cmp = tk.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return tk.Kind switch
            {
                TokenKind.Contains => ls.Contains(rs, cmp),
                TokenKind.BeginsWith => ls.StartsWith(rs, cmp),
                TokenKind.EndsWith => ls.EndsWith(rs, cmp),
                _ => false
            };
        }

        if (tk.Kind == TokenKind.Op)
        {
            idx++;
            object? rhs = ReadValue(target, tokens, ref idx, args);
            return CompareValues(lhs, rhs, tk.Text);
        }

        return ToBool(lhs);
    }

    private static List<object?> ReadSetValues(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        var items = new List<object?>();
        if (idx < tokens.Count && tokens[idx].Kind == TokenKind.LBrace)
        {
            idx++;
            while (idx < tokens.Count && tokens[idx].Kind != TokenKind.RBrace)
            {
                if (tokens[idx].Kind == TokenKind.Comma) { idx++; continue; }
                items.Add(ReadValue(target, tokens, ref idx, args));
            }
            if (idx < tokens.Count && tokens[idx].Kind == TokenKind.RBrace) idx++;
        }
        else if (ReadValue(target, tokens, ref idx, args) is IEnumerable en && en is not string)
        {
            foreach (var item in en) items.Add(item);
        }
        return items;
    }

    private static object? ReadValue(object target, List<Token> tokens, ref int idx, QueryArgument[] args)
    {
        if (idx >= tokens.Count) return null;
        var tk = tokens[idx++];
        switch (tk.Kind)
        {
            case TokenKind.String: return tk.Text;
            case TokenKind.Number:
                if (tk.Text.Contains('.', StringComparison.Ordinal) &&
                    double.TryParse(tk.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return d;
                if (long.TryParse(tk.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    return l;
                return 0;
            case TokenKind.Param:
                return int.TryParse(tk.Text, out int pIdx) && pIdx >= 0 && pIdx < args.Length ? args[pIdx].Value.AsAny() : null;
            case TokenKind.Ident:
                if (tk.Text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (tk.Text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                if (tk.Text.Equals("null", StringComparison.OrdinalIgnoreCase) || tk.Text.Equals("nil", StringComparison.OrdinalIgnoreCase)) return null;
                return ResolvePath(target, tk.Text);
            default:
                return null;
        }
    }

    private static object? ResolvePath(object target, string path)
    {
        object? curr = target;
        foreach (string part in path.Split('.'))
        {
            if (curr == null) return null;
            if (part == "@count")
            {
                if (curr is ICollection col) return col.Count;
                if (curr is IEnumerable en) return en.Cast<object>().Count();
                return 0;
            }
            var prop = curr.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop == null) return null;
            curr = prop.GetValue(curr);
        }
        return curr;
    }

    private static bool ToBool(object? val) => val is bool b ? b : val != null;

    private static bool ValuesEqual(object? a, object? b) => CompareValues(a, b, "==");

    private static bool CompareValues(object? a, object? b, string op)
    {
        if (a == null || b == null)
        {
            bool eq = a == null && b == null;
            return op switch
            {
                "==" or "=" => eq,
                "!=" or "<>" => !eq,
                _ => false
            };
        }

        if (a is Enum ea) a = Convert.ToInt64(ea, CultureInfo.InvariantCulture);
        if (b is Enum eb) b = Convert.ToInt64(eb, CultureInfo.InvariantCulture);

        int cmp;
        if (IsNumeric(a) && IsNumeric(b))
        {
            double da = Convert.ToDouble(a, CultureInfo.InvariantCulture);
            double db = Convert.ToDouble(b, CultureInfo.InvariantCulture);
            cmp = da.CompareTo(db);
        }
        else if (a is DateTimeOffset dtoA && b is DateTimeOffset dtoB)
        {
            cmp = dtoA.CompareTo(dtoB);
        }
        else if (a is IComparable ca && a.GetType() == b.GetType())
        {
            cmp = ca.CompareTo(b);
        }
        else
        {
            bool eq = Equals(a, b);
            return op switch
            {
                "==" or "=" => eq,
                "!=" or "<>" => !eq,
                _ => false
            };
        }

        return op switch
        {
            "==" or "=" => cmp == 0,
            "!=" or "<>" => cmp != 0,
            ">" => cmp > 0,
            ">=" => cmp >= 0,
            "<" => cmp < 0,
            "<=" => cmp <= 0,
            _ => false
        };
    }

    private static bool IsNumeric(object v)
        => v is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
}
