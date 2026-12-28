using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Siphon.Core;


/// <summary>
/// 无 Node.js 时使用的极简 PAC 解释器：支持 if/else/return/var、常见比较/逻辑运算、
/// shExpMatch / dnsDomainIs / isInNet / isPlainHostName 等 PAC 标准辅助函数。
/// 它只解释 PAC 常用的 JavaScript 子集；语法不支持时抛异常，而不是假装成功。
/// </summary>
internal static class PacMiniRuntime
{
    public static string Run(string script, string url, string host)
    {
        var lexer = new Lexer(script);
        var tokens = lexer.Tokenize();
        var parser = new Parser(tokens);
        var functions = parser.ParseProgram();
        if (!functions.TryGetValue("FindProxyForURL", out var find) || find.Parameters.Count < 2)
        {
            throw new InvalidOperationException(L10n.T("PAC 脚本没有定义 FindProxyForURL(url, host)"));
        }

        var globals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["url"] = url,
            ["host"] = host
        };
        foreach (var builtin in Builtins.All)
        {
            globals[builtin.Key] = builtin.Value;
        }

        var environment = new EnvironmentScope(globals);
        var returned = new Interpreter(environment, functions).Invoke(find, new object?[] { url, host });
        if (returned is null)
        {
            throw new InvalidOperationException(L10n.T("FindProxyForURL 没有返回代理指令字符串"));
        }

        return Interpreter.ToJsString(returned);
    }

    internal sealed class EnvironmentScope
    {
        private readonly Dictionary<string, object?> _values;
        private readonly EnvironmentScope? _parent;

        public EnvironmentScope(Dictionary<string, object?> values) => _values = values;
        public EnvironmentScope(EnvironmentScope parent)
        {
            _parent = parent;
            _values = new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        public object? Get(string name)
        {
            if (_values.TryGetValue(name, out var value))
            {
                return value;
            }

            return _parent is not null ? _parent.Get(name) : null;
        }

        public void Set(string name, object? value) => _values[name] = value;
    }

    internal sealed record FunctionDef(string Name, List<string> Parameters, List<Statement> Body);

    internal abstract record Statement;
    internal sealed record ReturnStatement(Expression? Value) : Statement;
    internal sealed record IfStatement(Expression Condition, Statement Then, Statement? Else) : Statement;
    internal sealed record BlockStatement(List<Statement> Statements) : Statement;
    internal sealed record ExpressionStatement(Expression Value) : Statement;
    internal sealed record VarStatement(string Name, Expression? Value) : Statement;

    internal abstract record Expression;
    internal sealed record LiteralExpression(object? Value) : Expression;
    internal sealed record IdentifierExpression(string Name) : Expression;
    internal sealed record UnaryExpression(string Operator, Expression Operand) : Expression;
    internal sealed record BinaryExpression(string Operator, Expression Left, Expression Right) : Expression;
    internal sealed record ConditionalExpression(Expression Condition, Expression WhenTrue, Expression WhenFalse) : Expression;
    internal sealed record CallExpression(Expression Target, List<Expression> Arguments) : Expression;
    internal sealed record MemberExpression(Expression Target, string Name, bool IsMethod) : Expression;

    private enum TokenKind
    {
        Eof, Identifier, String, Number, Boolean, Symbol
    }

    private readonly record struct Token(TokenKind Kind, string Text, object? Value);

    private sealed class Lexer
    {
        private readonly string _source;
        private int _pos;

        public Lexer(string source) => _source = source;

        public List<Token> Tokenize()
        {
            var tokens = new List<Token>();
            while (true)
            {
                SkipIgnored();
                if (_pos >= _source.Length)
                {
                    tokens.Add(new Token(TokenKind.Eof, "", null));
                    return tokens;
                }

                var c = _source[_pos];
                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    var start = _pos++;
                    while (_pos < _source.Length && (char.IsLetterOrDigit(_source[_pos]) || _source[_pos] is '_' or '$'))
                    {
                        _pos++;
                    }

                    var word = _source[start.._pos];
                    tokens.Add(word switch
                    {
                        "true" => new Token(TokenKind.Boolean, word, true),
                        "false" => new Token(TokenKind.Boolean, word, false),
                        "null" => new Token(TokenKind.Boolean, word, null),
                        _ => new Token(TokenKind.Identifier, word, null)
                    });
                    continue;
                }

                if (char.IsDigit(c))
                {
                    var start = _pos++;
                    while (_pos < _source.Length && (char.IsDigit(_source[_pos]) || _source[_pos] == '.'))
                    {
                        _pos++;
                    }

                    var text = _source[start.._pos];
                    tokens.Add(new Token(TokenKind.Number, text,
                        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0d));
                    continue;
                }

                if (c is '\'' or '"')
                {
                    tokens.Add(ReadString(c));
                    continue;
                }

                var symbol = ReadSymbol();
                tokens.Add(new Token(TokenKind.Symbol, symbol, null));
            }
        }

        private Token ReadString(char quote)
        {
            _pos++;
            var sb = new StringBuilder();
            while (_pos < _source.Length)
            {
                var c = _source[_pos++];
                if (c == quote)
                {
                    return new Token(TokenKind.String, sb.ToString(), sb.ToString());
                }

                if (c == '\\' && _pos < _source.Length)
                {
                    var escaped = _source[_pos++];
                    sb.Append(escaped switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '\\' => '\\',
                        '\'' => '\'',
                        '"' => '"',
                        _ => escaped
                    });
                }
                else
                {
                    sb.Append(c);
                }
            }

            throw new FormatException(L10n.T("PAC 脚本存在未闭合的字符串"));
        }

        private string ReadSymbol()
        {
            foreach (var op in new[] { "===", "!==", "==", "!=", "<=", ">=", "&&", "||" })
            {
                if (_source.AsSpan(_pos).StartsWith(op, StringComparison.Ordinal))
                {
                    _pos += op.Length;
                    return op;
                }
            }

            return _source[_pos++].ToString();
        }

        private void SkipIgnored()
        {
            while (_pos < _source.Length)
            {
                if (char.IsWhiteSpace(_source[_pos]))
                {
                    _pos++;
                }
                else if (_source.AsSpan(_pos).StartsWith("//", StringComparison.Ordinal))
                {
                    var end = _source.IndexOf('\n', _pos);
                    _pos = end < 0 ? _source.Length : end + 1;
                }
                else if (_source.AsSpan(_pos).StartsWith("/*", StringComparison.Ordinal))
                {
                    var end = _source.IndexOf("*/", _pos, StringComparison.Ordinal);
                    _pos = end < 0 ? _source.Length : end + 2;
                }
                else
                {
                    return;
                }
            }
        }
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _index;
        private readonly Dictionary<string, FunctionDef> _functions = new(StringComparer.Ordinal);

        public Parser(List<Token> tokens) => _tokens = tokens;

        public Dictionary<string, FunctionDef> ParseProgram()
        {
            while (Current.Kind != TokenKind.Eof)
            {
                ParseStatement();
            }

            return _functions;
        }

        private Token Current => _tokens[_index];
        private Token Next => _tokens[Math.Min(_index + 1, _tokens.Count - 1)];

        private Token Consume()
        {
            var token = Current;
            _index++;
            return token;
        }

        private bool Is(string text) => Current.Kind == TokenKind.Symbol && Current.Text == text;

        private void Expect(string text)
        {
            if (!Is(text))
            {
                throw new FormatException(L10n.T("PAC 脚本语法错误：期望 '{0}'，实际为 '{1}'", text, Current.Text));
            }

            Consume();
        }

        private Statement ParseStatement()
        {
            if (Current.Kind == TokenKind.Identifier && Current.Text == "function")
            {
                return ParseFunction();
            }

            if (Is("{"))
            {
                Consume();
                var statements = new List<Statement>();
                while (!Is("}") && Current.Kind != TokenKind.Eof)
                {
                    statements.Add(ParseStatement());
                }

                Expect("}");
                return new BlockStatement(statements);
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "if")
            {
                Consume();
                Expect("(");
                var condition = ParseExpression();
                Expect(")");
                var then = ParseStatement();
                Statement? otherwise = null;
                if (Current.Kind == TokenKind.Identifier && Current.Text == "else")
                {
                    Consume();
                    otherwise = ParseStatement();
                }

                return new IfStatement(condition, then, otherwise);
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "return")
            {
                Consume();
                Expression? value = null;
                if (!Is(";") && !Is("}") && Current.Kind != TokenKind.Eof)
                {
                    value = ParseExpression();
                }

                if (Is(";"))
                {
                    Consume();
                }

                return new ReturnStatement(value);
            }

            if (Current.Kind == TokenKind.Identifier &&
                Current.Text is "var" or "let" or "const")
            {
                Consume();
                if (Current.Kind != TokenKind.Identifier)
                {
                    throw new FormatException(L10n.T("PAC 脚本变量声明缺少名称"));
                }

                var name = Consume().Text;
                Expression? value = null;
                if (Is("="))
                {
                    Consume();
                    value = ParseExpression();
                }

                if (Is(";"))
                {
                    Consume();
                }

                return new VarStatement(name, value);
            }

            var expression = ParseExpression();
            if (Is(";"))
            {
                Consume();
            }

            return new ExpressionStatement(expression);
        }

        private Statement ParseFunction()
        {
            Consume(); // function
            if (Current.Kind != TokenKind.Identifier)
            {
                throw new FormatException(L10n.T("PAC function 声明缺少名称"));
            }

            var name = Consume().Text;
            Expect("(");
            var parameters = new List<string>();
            while (!Is(")"))
            {
                if (Current.Kind != TokenKind.Identifier)
                {
                    throw new FormatException(L10n.T("PAC function 参数无效"));
                }

                parameters.Add(Consume().Text);
                if (Is(","))
                {
                    Consume();
                    continue;
                }

                break;
            }

            Expect(")");
            Expect("{");
            var body = new List<Statement>();
            while (!Is("}") && Current.Kind != TokenKind.Eof)
            {
                body.Add(ParseStatement());
            }

            Expect("}");
            var def = new FunctionDef(name, parameters, body);
            _functions[name] = def;
            return new ExpressionStatement(new LiteralExpression(def));
        }

        private Expression ParseExpression() => ParseConditional();

        private Expression ParseConditional()
        {
            var condition = ParseBinary(0);
            if (Is("?"))
            {
                Consume();
                var whenTrue = ParseExpression();
                Expect(":");
                var whenFalse = ParseExpression();
                return new ConditionalExpression(condition, whenTrue, whenFalse);
            }

            return condition;
        }

        private static readonly string[][] Precedence =
        {
            new[] { "||" },
            new[] { "&&" },
            new[] { "==", "!=", "===", "!==" },
            new[] { "<", ">", "<=", ">=" },
            new[] { "+", "-" },
            new[] { "*", "/", "%" }
        };

        private Expression ParseBinary(int level)
        {
            if (level >= Precedence.Length)
            {
                return ParseUnary();
            }

            var left = ParseBinary(level + 1);
            while (Current.Kind == TokenKind.Symbol && Precedence[level].Contains(Current.Text))
            {
                var op = Consume().Text;
                var right = ParseBinary(level + 1);
                left = new BinaryExpression(op, left, right);
            }

            return left;
        }

        private Expression ParseUnary()
        {
            if (Current.Kind == TokenKind.Symbol && Current.Text is "!" or "-" or "+")
            {
                var op = Consume().Text;
                return new UnaryExpression(op, ParseUnary());
            }

            return ParsePostfix();
        }

        private Expression ParsePostfix()
        {
            var expression = ParsePrimary();
            while (true)
            {
                if (Is("."))
                {
                    Consume();
                    if (Current.Kind != TokenKind.Identifier)
                    {
                        throw new FormatException(L10n.T("PAC 成员访问缺少属性名"));
                    }

                    expression = new MemberExpression(expression, Consume().Text, Is("("));
                }
                else if (Is("("))
                {
                    Consume();
                    var arguments = new List<Expression>();
                    while (!Is(")"))
                    {
                        arguments.Add(ParseExpression());
                        if (Is(","))
                        {
                            Consume();
                            continue;
                        }

                        break;
                    }

                    Expect(")");
                    expression = new CallExpression(expression, arguments);
                }
                else
                {
                    return expression;
                }
            }
        }

        private Expression ParsePrimary()
        {
            var token = Current;
            switch (token.Kind)
            {
                case TokenKind.String:
                case TokenKind.Number:
                case TokenKind.Boolean:
                    Consume();
                    return new LiteralExpression(token.Value);
                case TokenKind.Identifier:
                    Consume();
                    return new IdentifierExpression(token.Text);
                default:
                    if (Is("("))
                    {
                        Consume();
                        var inner = ParseExpression();
                        Expect(")");
                        return inner;
                    }

                    throw new FormatException(L10n.T("PAC 脚本语法错误：意外的 '{0}'", token.Text));
            }
        }
    }

    private sealed class ReturnSignal : Exception
    {
        public ReturnSignal(object? value) => Value = value;
        public object? Value { get; }
    }

    private sealed class Interpreter
    {
        private readonly EnvironmentScope _scope;
        private readonly Dictionary<string, FunctionDef> _functions;

        public Interpreter(EnvironmentScope scope, Dictionary<string, FunctionDef> functions)
        {
            _scope = scope;
            _functions = functions;
        }

        public object? Invoke(FunctionDef function, object?[] arguments)
        {
            var scope = new EnvironmentScope(_scope);
            for (var i = 0; i < function.Parameters.Count; i++)
            {
                scope.Set(function.Parameters[i], i < arguments.Length ? arguments[i] : null);
            }

            var interpreter = new Interpreter(scope, _functions);
            try
            {
                interpreter.Execute(function.Body);
                return null;
            }
            catch (ReturnSignal signal)
            {
                return signal.Value;
            }
        }

        private void Execute(List<Statement> statements)
        {
            foreach (var statement in statements)
            {
                Execute(statement);
            }
        }

        private void Execute(Statement statement)
        {
            switch (statement)
            {
                case ReturnStatement ret:
                    throw new ReturnSignal(ret.Value is null ? null : Evaluate(ret.Value));
                case BlockStatement block:
                    Execute(block.Statements);
                    break;
                case IfStatement branch:
                    if (Truthy(Evaluate(branch.Condition)))
                    {
                        Execute(branch.Then);
                    }
                    else if (branch.Else is not null)
                    {
                        Execute(branch.Else);
                    }

                    break;
                case VarStatement variable:
                    _scope.Set(variable.Name, variable.Value is null ? null : Evaluate(variable.Value));
                    break;
                case ExpressionStatement expression:
                    Evaluate(expression.Value);
                    break;
            }
        }

        private object? Evaluate(Expression expression)
        {
            switch (expression)
            {
                case LiteralExpression literal:
                    return literal.Value;
                case IdentifierExpression identifier:
                    return _scope.Get(identifier.Name);
                case UnaryExpression unary:
                {
                    var operand = Evaluate(unary.Operand);
                    return unary.Operator switch
                    {
                        "!" => !Truthy(operand),
                        "-" => -ToNumber(operand),
                        "+" => ToNumber(operand),
                        _ => throw new FormatException(L10n.T("PAC 不支持的一元运算符：{0}", unary.Operator))
                    };
                }
                case ConditionalExpression conditional:
                    return Truthy(Evaluate(conditional.Condition))
                        ? Evaluate(conditional.WhenTrue)
                        : Evaluate(conditional.WhenFalse);
                case BinaryExpression binary:
                    return EvaluateBinary(binary);
                case CallExpression call:
                {
                    var target = Evaluate(call.Target);
                    var args = call.Arguments.Select(Evaluate).ToArray();
                    return target switch
                    {
                        FunctionDef function => Invoke(function, args),
                        Func<object?[], object?> builtin => builtin(args),
                        _ => throw new InvalidOperationException(L10n.T("PAC 调用了不支持的函数：{0}", call.Target))
                    };
                }
                case MemberExpression member:
                    return EvaluateMember(member);
                default:
                    throw new FormatException(L10n.T("PAC 表达式不受支持"));
            }
        }

        private object? EvaluateMember(MemberExpression member)
        {
            var target = Evaluate(member.Target);
            if (member.IsMethod)
            {
                return new Func<object?[], object?>(args => CallMember(target, member.Name, args));
            }

            if (target is string text && member.Name == "length")
            {
                return (double)text.Length;
            }

            return null;
        }

        private object? EvaluateBinary(BinaryExpression binary)
        {
            var left = Evaluate(binary.Left);
            // 短路求值：PAC 脚本常用 && / || 保护 dnsResolve 等调用。
            if (binary.Operator == "&&")
            {
                return Truthy(left) ? Evaluate(binary.Right) : left;
            }

            if (binary.Operator == "||")
            {
                return Truthy(left) ? left : Evaluate(binary.Right);
            }

            var right = Evaluate(binary.Right);
            return binary.Operator switch
            {
                "==" or "===" => LooseEquals(left, right),
                "!=" or "!==" => !LooseEquals(left, right),
                "<" => Compare(left, right) < 0,
                ">" => Compare(left, right) > 0,
                "<=" => Compare(left, right) <= 0,
                ">=" => Compare(left, right) >= 0,
                "+" => left is string || right is string
                    ? ToJsString(left) + ToJsString(right)
                    : ToNumber(left) + ToNumber(right),
                "-" => ToNumber(left) - ToNumber(right),
                "*" => ToNumber(left) * ToNumber(right),
                "/" => ToNumber(left) / ToNumber(right),
                "%" => ToNumber(left) % ToNumber(right),
                _ => throw new FormatException(L10n.T("PAC 不支持的运算符：{0}", binary.Operator))
            };
        }

        private static int Compare(object? left, object? right)
            => left is string || right is string
                ? string.CompareOrdinal(ToJsString(left), ToJsString(right))
                : ToNumber(left).CompareTo(ToNumber(right));

        private static bool LooseEquals(object? left, object? right)
        {
            if (left is null || right is null)
            {
                return left is null && right is null;
            }

            if (left is bool || right is bool)
            {
                return Truthy(left) == Truthy(right);
            }

            if (left is string || right is string)
            {
                return string.Equals(ToJsString(left), ToJsString(right), StringComparison.Ordinal);
            }

            return ToNumber(left).Equals(ToNumber(right));
        }

        internal static bool Truthy(object? value) => value switch
        {
            null => false,
            bool b => b,
            double d => d != 0 && !double.IsNaN(d),
            int i => i != 0,
            long l => l != 0,
            string s => s.Length > 0,
            _ => true
        };

        private static double ToNumber(object? value) => value switch
        {
            double d => d,
            int i => i,
            long l => l,
            bool b => b ? 1d : 0d,
            null => 0d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => double.NaN
        };

        internal static string ToJsString(object? value) => value switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            string s => s,
            FunctionDef => "[function]",
            _ => value.ToString() ?? ""
        };

        private static object? CallMember(object? target, string name, object?[] args)
        {
            if (target is not string text)
            {
                throw new InvalidOperationException(L10n.T("PAC 不支持对 {0} 调用 .{1}()", target?.GetType().Name ?? "null", name));
            }

            var arg = args.Length > 0 ? ToJsString(args[0]) : "";
            return name switch
            {
                "indexOf" => (double)text.IndexOf(arg, StringComparison.Ordinal),
                "lastIndexOf" => (double)text.LastIndexOf(arg, StringComparison.Ordinal),
                "toLowerCase" => text.ToLowerInvariant(),
                "toUpperCase" => text.ToUpperInvariant(),
                "startsWith" => text.StartsWith(arg, StringComparison.Ordinal),
                "endsWith" => text.EndsWith(arg, StringComparison.Ordinal),
                "substring" => Substring(text, args, false),
                "slice" => Substring(text, args, true),
                "match" => text.Contains(arg, StringComparison.OrdinalIgnoreCase),
                _ => throw new InvalidOperationException(L10n.T("PAC 不支持字符串方法 .{0}()", name))
            };
        }

        private static string Substring(string text, object?[] args, bool allowNegative)
        {
            if (args.Length == 0)
            {
                return text;
            }

            var start = (int)ToNumber(args[0]);
            if (allowNegative && start < 0)
            {
                start = Math.Max(0, text.Length + start);
            }

            start = Math.Clamp(start, 0, text.Length);
            if (args.Length < 2)
            {
                return text[start..];
            }

            var end = (int)ToNumber(args[1]);
            if (allowNegative && end < 0)
            {
                end = Math.Max(0, text.Length + end);
            }

            end = Math.Clamp(end, start, text.Length);
            return text[start..end];
        }
    }

    private static class Builtins
    {
        public static readonly Dictionary<string, Func<object?[], object?>> All = new(StringComparer.Ordinal)
        {
            ["isPlainHostName"] = args => !ToText(args, 0).Contains('.'),
            ["dnsDomainIs"] = args =>
            {
                var host = ToText(args, 0).ToLowerInvariant();
                var domain = ToText(args, 1).ToLowerInvariant();
                return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
            },
            ["localHostOrDomainIs"] = args =>
            {
                var host = ToText(args, 0);
                var domain = ToText(args, 1);
                return host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                       || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
            },
            // 真实 DNS 语义：PAC 脚本大量用 dnsResolve/isInNet 做内网分流，
            // 恒 false 会把内网站点全判成走代理。解析失败按 PAC 惯例返回 false / 空串。
            ["isResolvable"] = args => ResolveAddresses(ToText(args, 0)).Count > 0,
            ["isResolvableEx"] = args => ResolveAddresses(ToText(args, 0)).Count > 0,
            ["dnsResolve"] = args =>
            {
                var addresses = ResolveAddresses(ToText(args, 0));
                var first = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            ?? addresses.FirstOrDefault();
                return first?.ToString() ?? "";
            },
            ["dnsResolveEx"] = args =>
            {
                var addresses = ResolveAddresses(ToText(args, 0));
                return string.Join(';', addresses.Select(a => a.ToString()));
            },
            ["myIpAddress"] = _ => LocalIp(),
            ["myIpAddressEx"] = _ => LocalIpEx(),
            ["clientIPAddress"] = _ => LocalIp(),
            ["weekdayRange"] = _ => false,
            ["dateRange"] = _ => false,
            ["timeRange"] = _ => false,
            ["shExpMatch"] = args =>
            {
                var pattern = Regex.Escape(ToText(args, 1))
                    .Replace("\\*", ".*", StringComparison.Ordinal)
                    .Replace("\\?", ".", StringComparison.Ordinal);
                return Regex.IsMatch(ToText(args, 0), "^" + pattern + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            },
            ["isInNet"] = args => IsInNet(ToText(args, 0), ToText(args, 1), ToText(args, 2))
        };

        private static string ToText(object?[] args, int index)
            => index < args.Length ? Interpreter.ToJsString(args[index]) : "";

        private static string LocalIp()
        {
            try
            {
                foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        return address.ToString();
                    }
                }
            }
            catch
            {
                // 解析失败时给出确定性的本地地址，不伪造远程结果。
            }

            return "127.0.0.1";
        }

        private static string LocalIpEx()
        {
            try
            {
                var addresses = Dns.GetHostAddresses(Dns.GetHostName())
                    .Select(a => a.ToString()).Distinct().ToList();
                return addresses.Count > 0 ? string.Join(';', addresses) : "::1";
            }
            catch
            {
                return "::1";
            }
        }

        /// <summary>同步解析主机名的全部地址（PAC 内建函数是同步语义）；失败返回空列表。</summary>
        private static List<IPAddress> ResolveAddresses(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return [];
            }

            if (IPAddress.TryParse(host, out var literal))
            {
                return [literal];
            }

            try
            {
                return [.. Dns.GetHostAddresses(host.Trim())];
            }
            catch
            {
                return [];
            }
        }

        private static bool IsInNet(string host, string pattern, string mask)
        {
            if (!IPAddress.TryParse(pattern, out var network) || network.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return false;
            }

            byte[] maskBytes;
            if (IPAddress.TryParse(mask, out var maskAddress) &&
                maskAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                maskBytes = maskAddress.GetAddressBytes();
            }
            else if (int.TryParse(mask, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefix) &&
                     prefix is >= 0 and <= 32)
            {
                maskBytes = new byte[4];
                for (var i = 0; i < 4; i++)
                {
                    var bits = Math.Clamp(prefix - i * 8, 0, 8);
                    maskBytes[i] = (byte)(0xFF << (8 - bits));
                }
            }
            else
            {
                return false;
            }

            if (!IPAddress.TryParse(host, out var target))
            {
                try
                {
                    target = Dns.GetHostAddresses(host).FirstOrDefault(
                        a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                }
                catch
                {
                    return false;
                }
            }

            if (target is null || target.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return false;
            }

            var expected = network.GetAddressBytes();
            var actual = target.GetAddressBytes();
            for (var i = 0; i < 4; i++)
            {
                if ((expected[i] & maskBytes[i]) != (actual[i] & maskBytes[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }
}

// MARK: - IFeatureService 服务

