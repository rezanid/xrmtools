#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class ODataUndefinedVariableException(string message) : FormatException(message);

internal readonly struct ODataTargetPart(int line, int column, int offset, int length, int trailingWhitespace = 0)
{
    public int Line { get; } = line;
    public int Column { get; } = column;
    public int Offset { get; } = offset;
    public int Length { get; } = length;
    public int TrailingWhitespace { get; } = trailingWhitespace;
}

internal sealed class ODataRequest
{
    public int Line { get; set; }
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public int? BodyStartLine { get; set; }
    public string Name { get; set; } = "";
    public string RequestName { get; set; } = "";
    public string Method { get; set; } = "GET";
    public string Target { get; set; } = "";
    public string Body { get; set; } = "";
    public string ExecutableText { get; set; } = "";
    public List<KeyValuePair<string, string>> Headers { get; } = [];
    public List<ODataGuard> Guards { get; } = [];
    public List<ODataAssertion> Assertions { get; } = [];
    public string? Error { get; set; }
}

/// <summary>A deliberately bounded HTTP-like format. Parsing never authenticates or executes requests.</summary>
internal sealed class ODataDocument
{
    internal static readonly Regex Variable = new(@"\{\{\s*([^{}]+?)\s*\}\}", RegexOptions.Compiled);
    public List<ODataRequest> Requests { get; } = [];
    public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EnvironmentVariables { get; } = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> EffectiveVariables
    {
        get
        {
            var variables = new Dictionary<string, string>(EnvironmentVariables, StringComparer.Ordinal);
            foreach (var variable in Variables) variables[variable.Key] = variable.Value;
            return variables;
        }
    }
    public List<string> Errors { get; } = [];

    public void SetEnvironmentVariables(IReadOnlyDictionary<string, string> variables)
    {
        EnvironmentVariables.Clear();
        foreach (var variable in variables) EnvironmentVariables[variable.Key] = variable.Value;
    }

    public static ODataDocument Parse(string text, Action<int, int, string>? scanReferences = null,
        Action<int, int, string>? duplicateName = null, Action<int, int, string, bool>? declaration = null,
        Action<int, int, int, string>? guardError = null, Action<int, int, int, string>? assertionError = null,
        Action<int, int, int, string>? syntaxError = null,
        Action<int, string, string, ODataTargetPart[]>? requestTarget = null)
    {
        var document = new ODataDocument();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        ODataRequest? request = null;
        bool body = false;
        bool allowsBodyComments = true;
        var bodyLines = new List<string>();
        var executableLines = new List<string>();
        var guards = new List<ODataGuard>();
        var assertions = new List<ODataAssertion>();
        string name = "";
        string requestName = "";
        int nameLine = 0, nameColumn = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        int sectionLine = 0;
        void Finish(int endLine)
        {
            if (request != null)
            {
                request.Body = string.Join("\n", bodyLines).TrimEnd('\n');
                request.ExecutableText = string.Join("\n", executableLines).TrimEnd('\n');
                request.EndLine = endLine;
            }
            request = null;
            body = false;
            allowsBodyComments = true;
            bodyLines.Clear();
            executableLines.Clear();
        }
        void DiscardGuards()
        {
            foreach (var guard in guards)
            {
                string message = "@if must precede a request in the same section.";
                guardError?.Invoke(guard.Line, 0, lines[guard.Line].Length, message);
            }
            guards.Clear();
        }
        void DiscardAssertions()
        {
            foreach (var assertion in assertions)
                assertionError?.Invoke(assertion.Line, 0, lines[assertion.Line].Length, "@assert must precede a request in the same section.");
            assertions.Clear();
        }
        void AddAssertion(string expression, int line, int column)
        {
            assertions.Add(new ODataAssertion(expression, line));
            try
            {
                var comparison = ODataAssertionComparison.Parse(expression);
                int rightOffset = expression.LastIndexOf(comparison.Right, StringComparison.Ordinal);
                scanReferences?.Invoke(line, column + rightOffset, comparison.Right);
            }
            catch (FormatException) { assertionError?.Invoke(line, column, Math.Max(1, expression.Length), ODataAssertionComparison.Invalid().Message); }
        }
        void AddGuard(string expression, int line, int column)
        {
            guards.Add(new ODataGuard(expression, line));
            scanReferences?.Invoke(line, column, expression);
            try { ODataGuardComparison.Parse(expression); }
            catch (FormatException)
            {
                string message = ODataGuardComparison.Invalid().Message;
                guardError?.Invoke(line, column, Math.Max(1, expression.Length), message);
            }
        }
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            int indentation = line.Length - line.AsSpan().TrimStart().Length;
            string ReportSyntaxError(string message)
            {
                syntaxError?.Invoke(i, indentation, trimmed.Length, message);
                return $"Line {i + 1}: {message}";
            }
            if (ODataSyntax.IsHeading(trimmed))
            {
                Finish(i);
                DiscardGuards();
                DiscardAssertions();
                sectionLine = i;
                name = trimmed.Substring(3).Trim();
                continue;
            }
            if (request == null)
            {
                if (ODataSyntax.IsComment(trimmed))
                {
                    var comment = trimmed.StartsWith("#") ? trimmed.Substring(1).TrimStart() : trimmed.Substring(2).TrimStart();
                    if (ODataSyntax.IsIfDirective(comment))
                    {
                        int expressionOffset = 3;
                        while (expressionOffset < comment.Length && char.IsWhiteSpace(comment[expressionOffset])) expressionOffset++;
                        AddGuard(comment.Substring(expressionOffset), i, indentation + trimmed.Length - comment.Length + expressionOffset);
                    }
                    else if (ODataSyntax.IsAssertDirective(comment))
                    {
                        int expressionOffset = 7;
                        while (expressionOffset < comment.Length && char.IsWhiteSpace(comment[expressionOffset])) expressionOffset++;
                        AddAssertion(comment.Substring(expressionOffset), i, indentation + trimmed.Length - comment.Length + expressionOffset);
                    }
                    else if (ODataSyntax.IsNameDirective(comment))
                    {
                        var matchName = Regex.Match(comment, @"^@name\s+([A-Za-z_][A-Za-z0-9_]*)\s*$", RegexOptions.CultureInvariant);
                        if (!matchName.Success) document.Errors.Add(ReportSyntaxError("expected # @name identifier (letters, digits, underscores; starting with a letter or underscore)."));
                        else if (requestName.Length != 0)
                        {
                            document.Errors.Add($"Line {i + 1}: only one @name is allowed per request.");
                            duplicateName?.Invoke(i, indentation + trimmed.Length - comment.Length + matchName.Groups[1].Index, matchName.Groups[1].Value);
                        }
                        else
                        {
                            requestName = matchName.Groups[1].Value;
                            nameLine = i;
                            nameColumn = indentation + trimmed.Length - comment.Length + matchName.Groups[1].Index;
                        }
                    }
                    else if (ODataSyntax.MatchRequestLine(comment).Success)
                    {
                        requestName = "";
                        guards.Clear();
                        assertions.Clear();
                    }
                    continue;
                }
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("@"))
                {
                    var equals = trimmed.IndexOf('=');
                    var key = equals > 1 ? trimmed.Substring(1, equals - 1).Trim() : "";
                    if (!Regex.IsMatch(key, @"^[A-Za-z_][A-Za-z0-9_]*$")) document.Errors.Add(ReportSyntaxError("expected @name = value."));
                    else
                    {
                        document.Variables[key] = trimmed.Substring(equals + 1).Trim();
                        declaration?.Invoke(i, indentation + trimmed.IndexOf(key, 1, StringComparison.Ordinal), key, false);
                        scanReferences?.Invoke(i, indentation + equals + 1, trimmed.Substring(equals + 1));
                    }
                    continue;
                }
                var match = ODataSyntax.MatchRequestLine(trimmed);
                request = new ODataRequest { Line = i, StartLine = sectionLine, Name = name, RequestName = requestName };
                request.Guards.AddRange(guards);
                request.Assertions.AddRange(assertions);
                guards.Clear();
                assertions.Clear();
                if (requestName.Length != 0)
                {
                    declaration?.Invoke(nameLine, nameColumn, requestName, true);
                    if (!names.Add(requestName))
                    {
                        document.Errors.Add($"Line {nameLine + 1}: duplicate request name '{requestName}'. Request names are case-sensitive and must be unique.");
                        duplicateName?.Invoke(nameLine, nameColumn, requestName);
                    }
                }
                requestName = "";
                executableLines.Add(line);
                document.Requests.Add(request);
                if (!match.Success) request.Error = ReportSyntaxError("expected METHOD URL. Supported methods: GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS.");
                else
                {
                    request.Method = match.Groups[1].Value;
                    request.Target = match.Groups[2].Value;
                    int column = indentation + match.Groups[2].Index;
                    List<ODataTargetPart>? parts = requestTarget is null ? null :
                        [new(i, column, 0, request.Target.Length,
                            match.Groups[3].Success ? 0 : line.Length - column - request.Target.Length)];
                    scanReferences?.Invoke(i, column, request.Target);
                    if (match.Groups[3].Success && match.Groups[3].Value != "1.1")
                        request.Error = ReportSyntaxError("only HTTP/1.1 is supported.");
                    if (request.Method == "GET")
                    {
                        StringBuilder? combined = null;
                        bool hasQuery = ODataSyntax.HasTargetQuery(request.Target);
                        int queryIndentation = indentation;
                        string previous = request.Target;
                        while (i + 1 < lines.Length)
                        {
                            string next = lines[i + 1];
                            string option = next.Trim();
                            if (!ODataSyntax.IsHeading(option) && ODataSyntax.IsComment(option))
                            {
                                i++;
                                continue;
                            }
                            int nextColumn = next.Length - next.AsSpan().TrimStart().Length;
                            if (!ODataSyntax.TryContinueTarget(previous, option, nextColumn, queryIndentation,
                                hasQuery, out bool startsOption, out bool separate)) break;
                            i++;
                            combined ??= new StringBuilder(request.Target);
                            if (separate) combined.Append(' ');
                            parts?.Add(new(i, nextColumn, combined.Length, option.Length, next.Length - nextColumn - option.Length));
                            scanReferences?.Invoke(i, nextColumn, option);
                            combined.Append(option);
                            executableLines.Add(next);
                            hasQuery = true;
                            if (startsOption) queryIndentation = nextColumn;
                            previous = option;
                        }
                        if (combined is not null) request.Target = combined.ToString();
                    }
                    if (parts is not null) requestTarget!.Invoke(request.Line, request.Method, request.Target, parts.ToArray());
                }
                continue;
            }
            if (body)
            {
                if (allowsBodyComments && ODataSyntax.IsLineComment(trimmed))
                    bodyLines.Add(""); // Preserve document line positions for body completions and diagnostics.
                else
                {
                    bodyLines.Add(line);
                    executableLines.Add(line);
                    scanReferences?.Invoke(i, 0, line);
                }
                continue;
            }
            if (trimmed.Length == 0)
            {
                body = true;
                request.BodyStartLine = i + 1;
                executableLines.Add(line);
                continue;
            }
            if (ODataSyntax.IsComment(trimmed)) continue;
            executableLines.Add(line);
            int colon = line.IndexOf(':');
            if (colon <= 0) request.Error = ReportSyntaxError("expected a header, blank line before a body, or ### before another request.");
            else
            {
                string header = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                request.Headers.Add(new(header, value));
                if (header.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    allowsBodyComments = ODataSyntax.IsJsonMediaType(value);
                scanReferences?.Invoke(i, colon + 1, line.Substring(colon + 1));
            }
        }
        Finish(lines.Length);
        if (requestName.Length != 0)
        {
            const string message = "@name must precede a request.";
            document.Errors.Add(message);
            syntaxError?.Invoke(nameLine, nameColumn, requestName.Length, message);
        }
        DiscardGuards();
        DiscardAssertions();
        return document;
    }

    public ODataRequest? FindRequestAtLine(int line) => Requests.FirstOrDefault(r => r.StartLine <= line && line < r.EndLine);

    public string Expand(string value) => ExpandVariables(value, new HashSet<string>(StringComparer.Ordinal), false, null);

    internal string ExpandForInspection(string value)
        => ExpandVariables(value, new HashSet<string>(StringComparer.Ordinal), true, null, evaluateDynamic: false, limit: 4096);

    internal IReadOnlyCollection<string> GetDynamicDependencies(string name, CancellationToken token)
    {
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var variables = EffectiveVariables;
        pending.Push(name);
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            string key = pending.Pop();
            if (!visited.Add(key)) continue;
            if (ODataBuiltInVariables.All.ContainsKey(key)) dependencies.Add(key);
            else if (variables.TryGetValue(key, out var value))
                foreach (Match match in Variable.Matches(value))
                {
                    token.ThrowIfCancellationRequested();
                    pending.Push(match.Groups[1].Value.Trim());
                }
        }
        return dependencies;
    }

    private string ExpandVariables(string value, HashSet<string> stack, bool allowResponses, Dictionary<string, string>? used, bool evaluateDynamic = true, int limit = int.MaxValue, bool classifyMissing = false)
    {
        if (value.Length > limit) throw new FormatException("The variable is too large to expand for inspection.");
        var result = new StringBuilder();
        int last = 0;
        foreach (Match match in Variable.Matches(value))
        {
            result.Append(value, last, match.Index - last);
            string replacement = ExpandMatch(match);
            if (result.Length + replacement.Length > limit) throw new FormatException("The variable is too large to expand for inspection.");
            result.Append(replacement);
            last = match.Index + match.Length;
        }
        if (result.Length + value.Length - last > limit) throw new FormatException("The variable is too large to expand for inspection.");
        return result.Append(value, last, value.Length - last).ToString();

        string ExpandMatch(Match match)
        {
            string key = match.Groups[1].Value.Trim();
            if (ODataBuiltInVariables.All.TryGetValue(key, out var builtIn))
                return evaluateDynamic ? builtIn.Evaluate() : match.Value;
            if (allowResponses && key.Contains(".response")) return match.Value;
            if (!EffectiveVariables.TryGetValue(key, out var replacement))
            {
                string message = $"Undefined variable '{key}'. Define it with @name = value, provide it in the selected environment profile, or use a supported named response reference.";
                if (classifyMissing) throw new ODataUndefinedVariableException(message);
                throw new FormatException(message);
            }
            if (stack.Count >= 32 || !stack.Add(key)) throw new FormatException($"Cyclic or excessively nested variable '{key}'.");
            if (used != null) used[key] = replacement;
            try { return ExpandVariables(replacement, stack, allowResponses, used, evaluateDynamic, limit, classifyMissing); }
            finally { stack.Remove(key); }
        }
    }

    public ODataRequest Resolve(ODataRequest source) => Resolve(source, _ => null, _ => { });

    public ODataRequest Resolve(ODataRequest source, Func<string, ODataCapturedResponse?> resolver, Action<ODataCapturedResponse> onCaptureUsed, CancellationToken cancellationToken = default)
    {
        Validate(source);
        if (resolver == null) throw new ArgumentNullException(nameof(resolver));
        if (onCaptureUsed == null) throw new ArgumentNullException(nameof(onCaptureUsed));
        string ExpandValue(string text, bool json) => ODataResponseReferences.Substitute(ExpandVariables(text, new HashSet<string>(StringComparer.Ordinal), true, null), json, resolver, onCaptureUsed, cancellationToken: cancellationToken);
        var result = new ODataRequest { Line = source.Line, StartLine = source.StartLine, EndLine = source.EndLine, Name = source.Name, RequestName = source.RequestName,
            Method = source.Method, Target = ResolveTarget(source, resolver, onCaptureUsed, cancellationToken), Body = ExpandValue(source.Body, true) };
        foreach (var header in source.Headers) result.Headers.Add(new(header.Key, ExpandValue(header.Value, false)));
        result.Guards.AddRange(source.Guards);
        result.Assertions.AddRange(source.Assertions);
        if (result.Body.TrimStart().StartsWith("< ") || result.Body.TrimStart().StartsWith("> {%"))
            throw new FormatException("File includes and response scripts are not supported.");
        return result;
    }

    internal string ResolveTarget(ODataRequest source, Func<string, ODataCapturedResponse?> resolver,
        Action<ODataCapturedResponse> onCaptureUsed, CancellationToken cancellationToken = default)
    {
        string target = ExpandVariables(source.Target, new HashSet<string>(StringComparer.Ordinal), true, null);
        return ODataResponseReferences.Substitute(target, false, resolver, onCaptureUsed, target: true, cancellationToken);
    }

    public bool EvaluateGuards(ODataRequest request, Func<string, ODataCapturedResponse?> resolver, Action<ODataCapturedResponse> onCaptureUsed, CancellationToken token)
    {
        if (resolver == null) throw new ArgumentNullException(nameof(resolver));
        if (onCaptureUsed == null) throw new ArgumentNullException(nameof(onCaptureUsed));
        Validate(request, token);
        var comparisons = new List<ODataGuardComparison.Comparison>();
        foreach (var guard in request.Guards)
        {
            token.ThrowIfCancellationRequested();
            comparisons.Add(ODataGuardComparison.Parse(guard.Expression));
        }
        foreach (var comparison in comparisons)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!ODataGuardComparison.Evaluate(comparison, operand => ResolveComparisonOperand(operand, resolver, onCaptureUsed, token))) return false;
            }
            catch (FormatException) { throw new FormatException("Unable to evaluate @if comparison; check its operands and response references."); }
            catch (OverflowException) { throw new FormatException("Unable to evaluate @if comparison; a number is out of range."); }
        }
        return true;
    }

    private Newtonsoft.Json.Linq.JToken ResolveComparisonOperand(string operand, Func<string, ODataCapturedResponse?> resolver, Action<ODataCapturedResponse> onCaptureUsed, CancellationToken token, bool classifyMissing = false)
    {
        if (operand[0] == '"')
        {
            string content = ODataGuardComparison.Unquote(operand);
            string expanded = ExpandVariables(content, new HashSet<string>(StringComparer.Ordinal), true, null, classifyMissing: classifyMissing);
            return new Newtonsoft.Json.Linq.JValue(ODataResponseReferences.SubstituteGuard(expanded, resolver, onCaptureUsed, token));
        }
        var match = Variable.Match(operand);
        if (!match.Success) return ODataGuardComparison.ParseScalar(operand);
        string key = match.Groups[1].Value.Trim();
        if (key.Contains(".response")) return ODataResponseReferences.SelectScalar(key, resolver, onCaptureUsed, token);
        string value = ExpandVariables(operand, new HashSet<string>(StringComparer.Ordinal), true, null, classifyMissing: classifyMissing);
        return new Newtonsoft.Json.Linq.JValue(ODataResponseReferences.SubstituteGuard(value, resolver, onCaptureUsed, token));
    }
    public string Fingerprint(ODataRequest request)
    {
        if (request.Error != null) throw new FormatException(request.Error);
        ValidateGuards(request);
        ValidateAssertions(request);
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = new StringBuilder();
        void Add(string value) => text.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);
        void AddSource(string value)
        {
            Add(value);
            ExpandVariables(value, new HashSet<string>(StringComparer.Ordinal), true, used, evaluateDynamic: false);
        }
        Add(request.ExecutableText);
        Add(request.Guards.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var guard in request.Guards)
        {
            try
            {
                AddSource(guard.Expression);
                var comparison = ODataGuardComparison.Parse(guard.Expression);
                if (comparison.Left.StartsWith("\"", StringComparison.Ordinal)) AddSource(ODataGuardComparison.Unquote(comparison.Left));
                if (comparison.Right.StartsWith("\"", StringComparison.Ordinal)) AddSource(ODataGuardComparison.Unquote(comparison.Right));
            }
            catch (FormatException) { throw new FormatException("Unable to fingerprint @if comparison; check its variable references."); }
        }
        Add(request.Assertions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var assertion in request.Assertions)
        {
            Add(assertion.Expression);
            var comparison = ODataAssertionComparison.Parse(assertion.Expression);
            string operand = comparison.Right.StartsWith("\"", StringComparison.Ordinal) ? ODataGuardComparison.Unquote(comparison.Right) : comparison.Right;
            var pending = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            pending.Push(operand);
            while (pending.Count != 0)
                foreach (Match match in Variable.Matches(pending.Pop()))
                {
                    string key = match.Groups[1].Value.Trim();
                    if (!visited.Add(key) || key.Contains(".response") || ODataBuiltInVariables.All.ContainsKey(key)) continue;
                    if (EffectiveVariables.TryGetValue(key, out var value))
                    {
                        used[key] = value;
                        pending.Push(value);
                    }
                }
        }
        Add(request.Method);
        AddSource(request.Target);
        Add(request.Headers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var header in request.Headers) { Add(header.Key); AddSource(header.Value); }
        AddSource(request.Body);
        foreach (var variable in used.OrderBy(pair => pair.Key, StringComparer.Ordinal)) { Add(variable.Key); Add(variable.Value); }
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
    }

    private void Validate(ODataRequest request, CancellationToken token = default)
    {
        if (Errors.Count > 0) throw new FormatException(string.Join(Environment.NewLine, Errors));
        if (request.Error != null) throw new FormatException(request.Error);
        ValidateGuards(request, token);
        ValidateAssertions(request, token);
    }

    private static void ValidateGuards(ODataRequest request, CancellationToken token = default)
    {
        var errors = new List<string>();
        foreach (var guard in request.Guards)
        {
            token.ThrowIfCancellationRequested();
            try { ODataGuardComparison.Parse(guard.Expression); }
            catch (FormatException) { errors.Add($"Line {guard.Line + 1}: {ODataGuardComparison.Invalid().Message}"); }
        }
        if (errors.Count != 0) throw new FormatException(string.Join(Environment.NewLine, errors));
    }
    private static void ValidateAssertions(ODataRequest request, CancellationToken token = default)
    {
        var errors = new List<string>();
        foreach (var assertion in request.Assertions)
        {
            token.ThrowIfCancellationRequested();
            try { ODataAssertionComparison.Parse(assertion.Expression); }
            catch (FormatException) { errors.Add($"Line {assertion.Line + 1}: {ODataAssertionComparison.Invalid().Message}"); }
        }
        if (errors.Count != 0) throw new FormatException(string.Join(Environment.NewLine, errors));
    }

    public IReadOnlyList<ODataPreparedAssertion> PrepareAssertions(ODataRequest request, Func<string, ODataCapturedResponse?> resolver, Action<ODataCapturedResponse> onCaptureUsed, CancellationToken token)
    {
        if (resolver == null) throw new ArgumentNullException(nameof(resolver));
        if (onCaptureUsed == null) throw new ArgumentNullException(nameof(onCaptureUsed));
        Validate(request, token);
        var result = new List<ODataPreparedAssertion>();
        long retained = 0;
        int selectorPreviewBudget = 16384;
        const int retentionLimit = 4 * 1024 * 1024;
        foreach (var assertion in request.Assertions)
        {
            token.ThrowIfCancellationRequested();
            var comparison = ODataAssertionComparison.Parse(assertion.Expression);
            bool callbackFailed = false;
            bool selectorAvailable = retained + comparison.Left.Length <= retentionLimit;
            string selector = selectorAvailable ? comparison.Left : ODataAssertionComparison.Bound(comparison.Left);
            if (selectorAvailable) retained += selector.Length;
            else if (selector.Length <= selectorPreviewBudget) selectorPreviewBudget -= selector.Length;
            else selector = "[selector omitted]";
            try
            {
                var expected = ResolveComparisonOperand(comparison.Right, resolver, capture => { callbackFailed = true; onCaptureUsed(capture); callbackFailed = false; }, token, classifyMissing: true);
                long size = expected.Type == Newtonsoft.Json.Linq.JTokenType.String ? ((string)((Newtonsoft.Json.Linq.JValue)expected).Value!).Length : expected.ToString().Length;
                if (!selectorAvailable || retained + size > retentionLimit)
                    result.Add(new(assertion.Line, selector, comparison.Operator, null, "Assertion preparation limit exceeded.", ODataAssertionErrorKind.ExpectedUnavailable, ODataExpectedErrorKind.LimitExceeded));
                else
                {
                    retained += size;
                    result.Add(new(assertion.Line, selector, comparison.Operator, expected, null, ODataAssertionErrorKind.None, ODataExpectedErrorKind.None));
                }
            }
            catch (ODataUndefinedVariableException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.UnresolvedVariable, "Expected variable is not defined."); }
            catch (ODataMissingCaptureException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.MissingCapture, "Expected named response is unavailable."); }
            catch (ODataScalarSelectionException ex) when (!callbackFailed)
            {
                var kind = ex.Kind == ODataAssertionErrorKind.NonScalar ? ODataExpectedErrorKind.NonScalar :
                    ex.Kind == ODataAssertionErrorKind.InvalidJson ? ODataExpectedErrorKind.InvalidJson : ODataExpectedErrorKind.SelectorMissingOrWrongType;
                string message = kind == ODataExpectedErrorKind.NonScalar ? "Expected response selection is not a scalar." :
                    kind == ODataExpectedErrorKind.InvalidJson ? "Expected response body is not valid JSON." : "Expected response selector is missing or has the wrong type.";
                AddError(kind, message);
            }
            catch (FormatException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.Other, "Expected value unavailable; check variables and named response references."); }
            catch (OverflowException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.NumberOutOfRange, "Expected number is out of range."); }
            catch (System.IO.IOException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.BodyUnavailable, "Expected response body is unavailable."); }
            catch (UnauthorizedAccessException) when (!callbackFailed) { AddError(ODataExpectedErrorKind.BodyUnavailable, "Expected response body is unavailable."); }

            void AddError(ODataExpectedErrorKind kind, string message) =>
                result.Add(new(assertion.Line, selector, comparison.Operator, null, message, ODataAssertionErrorKind.ExpectedUnavailable, kind));
        }
        return result.AsReadOnly();
    }

    public IReadOnlyList<ODataAssertionResult> EvaluateAssertions(IReadOnlyList<ODataPreparedAssertion> assertions, int statusCode, ODataCapturedResponse response, CancellationToken token)
        => ODataAssertionComparison.Evaluate(assertions, statusCode, response, token);
}
