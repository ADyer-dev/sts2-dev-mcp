using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// One top-level class from the decompiled reference with its resolved parent, so property lookups can walk up to
/// the game's abstract base (<c>CardModel</c>, <c>ActModel</c>...) and pick up defaults like <c>IsWeak => false</c>.
/// Syntax only: there is no compilation or semantic model because every fact the compendium needs is a literal,
/// an expression-bodied property or an array initializer.
/// </summary>
public sealed class ParsedClass
{
    public required string File { get; init; }
    public required string Namespace { get; init; }
    public required string Name { get; init; }
    public required string? BaseName { get; init; }
    public required ClassDeclarationSyntax Decl { get; init; }
    public bool IsAbstract => Decl.Modifiers.Any(SyntaxKind.AbstractKeyword);
    public string FullName => $"{Namespace}.{Name}";
    public ParsedClass? Parent { get; set; }

    /// <summary>This class then each ancestor that was found in the index.</summary>
    public IEnumerable<ParsedClass> Chain()
    {
        for (var c = this; c is not null; c = c.Parent) yield return c;
    }

    /// <summary>Whether any ancestor (or this class) has the given name.</summary>
    public bool Derives(string baseName) => Chain().Any(c => c.Name == baseName);

    /// <summary>Nearest declaration of a property, walking up the chain.</summary>
    public PropertyDeclarationSyntax? Property(string name) => Chain()
        .Select(c => c.Decl.Members.OfType<PropertyDeclarationSyntax>().FirstOrDefault(p => p.Identifier.Text == name))
        .FirstOrDefault(p => p is not null);

    /// <summary>Nearest declaration of a method, walking up the chain.</summary>
    public MethodDeclarationSyntax? Method(string name) => Chain()
        .Select(c => c.Decl.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == name))
        .FirstOrDefault(m => m is not null);

    /// <summary>Nearest field with an initializer, walking up the chain.</summary>
    public VariableDeclaratorSyntax? Field(string name) => Chain()
        .SelectMany(c => c.Decl.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables))
        .FirstOrDefault(v => v.Identifier.Text == name);

    /// <summary>Whether the property is declared on this class itself, not inherited.</summary>
    public bool Declares(string propertyName) => Decl.Members.OfType<PropertyDeclarationSyntax>().Any(p => p.Identifier.Text == propertyName);

    /// <summary>The value expression of a property: expression body, getter expression body, or a single return.</summary>
    public ExpressionSyntax? PropertyExpr(string name) => Syntax.ValueExpr(Property(name));

    /// <summary>Resolves an identifier to a numeric value through the class's own consts and simple properties.</summary>
    public NumberValue? ResolveNumber(ExpressionSyntax expr, int depth = 0)
    {
        if (depth > 4) return null;
        var direct = Syntax.Number(expr);
        if (direct is not null) return direct;
        if (expr is IdentifierNameSyntax id)
        {
            var field = Field(id.Identifier.Text);
            if (field?.Initializer is not null) return ResolveNumber(field.Initializer.Value, depth + 1) ?? new NumberValue { Raw = Syntax.Compact(field.Initializer.Value) };
            var prop = PropertyExpr(id.Identifier.Text);
            if (prop is not null) return ResolveNumber(prop, depth + 1) ?? new NumberValue { Raw = Syntax.Compact(prop) };
            return null;
        }
        if (expr is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax } m)
            return ResolveNumber(m.Name, depth + 1);
        if (expr is ParenthesizedExpressionSyntax p) return ResolveNumber(p.Expression, depth + 1);
        if (expr is CastExpressionSyntax c) return ResolveNumber(c.Expression, depth + 1);
        return null;
    }
}

/// <summary>Small Roslyn helpers shared by the extractor and the rule reader.</summary>
public static partial class Syntax
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex Ws();

    [GeneratedRegex(@"global::_003C_003Ez__ReadOnly(Array|SingleElementList)")]
    private static partial Regex ReadOnlyWrapper();

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    /// <summary>Parses one file and returns its top-level classes (nested classes are skipped; the game keeps models top-level).</summary>
    public static IEnumerable<ParsedClass> Parse(string file, string relativeFile)
    {
        var text = File.ReadAllText(file);
        var root = CSharpSyntaxTree.ParseText(text, ParseOptions, file).GetCompilationUnitRoot();
        foreach (var cls in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<ClassDeclarationSyntax>())
        {
            var ns = cls.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
            yield return new ParsedClass
            {
                File = relativeFile,
                Namespace = ns,
                Name = cls.Identifier.Text,
                BaseName = BaseTypeName(cls),
                Decl = cls,
            };
        }
    }

    /// <summary>Identifier of the first base type, without generic arguments or qualification.</summary>
    public static string? BaseTypeName(ClassDeclarationSyntax cls)
    {
        var type = cls.BaseList?.Types.FirstOrDefault()?.Type;
        return type switch
        {
            GenericNameSyntax g => g.Identifier.Text,
            IdentifierNameSyntax i => i.Identifier.Text,
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            _ => null,
        };
    }

    /// <summary>Expression that a property evaluates to, when it is simple enough to read statically.</summary>
    public static ExpressionSyntax? ValueExpr(PropertyDeclarationSyntax? p)
    {
        if (p is null) return null;
        if (p.ExpressionBody is not null) return p.ExpressionBody.Expression;
        if (p.Initializer is not null) return p.Initializer.Value;
        var get = p.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
        if (get?.ExpressionBody is not null) return get.ExpressionBody.Expression;
        if (get?.Body is { Statements.Count: 1 } body && body.Statements[0] is ReturnStatementSyntax r) return r.Expression;
        return null;
    }

    /// <summary>Expression a method returns, when its body is an expression or a single return.</summary>
    public static ExpressionSyntax? ValueExpr(MethodDeclarationSyntax? m)
    {
        if (m is null) return null;
        if (m.ExpressionBody is not null) return m.ExpressionBody.Expression;
        if (m.Body is { Statements.Count: 1 } body && body.Statements[0] is ReturnStatementSyntax r) return r.Expression;
        return null;
    }

    /// <summary>Single-line source text with the decompiler's read-only collection wrappers shortened.</summary>
    public static string Compact(SyntaxNode? node, int max = 400)
    {
        if (node is null) return "";
        var s = Ws().Replace(ReadOnlyWrapper().Replace(node.ToString(), "ReadOnly$1"), " ").Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    /// <summary>Enum member name from <c>EnumType.Member</c>; null for anything else.</summary>
    public static string? EnumName(ExpressionSyntax? expr) => expr is MemberAccessExpressionSyntax m ? m.Name.Identifier.Text : null;

    /// <summary>All <c>EnumType.Member</c> accesses of one enum inside an expression, in source order, distinct.</summary>
    public static List<string> EnumMembers(SyntaxNode? node, string enumType) => node is null ? [] : node.DescendantNodesAndSelf()
        .OfType<MemberAccessExpressionSyntax>()
        .Where(m => m.Expression is IdentifierNameSyntax i && i.Identifier.Text == enumType)
        .Select(m => m.Name.Identifier.Text)
        .Distinct()
        .ToList();

    /// <summary>Type arguments of every <c>Method&lt;T&gt;()</c> call with the given method name, e.g. <c>ModelDb.Card&lt;Bash&gt;()</c>.</summary>
    public static List<string> GenericArgs(SyntaxNode? node, string methodName, int argIndex = 0) => node is null ? [] : node.DescendantNodesAndSelf()
        .OfType<GenericNameSyntax>()
        .Where(g => g.Identifier.Text == methodName && g.TypeArgumentList.Arguments.Count > argIndex)
        .Select(g => g.TypeArgumentList.Arguments[argIndex].ToString())
        .ToList();

    /// <summary>Same as <see cref="GenericArgs"/> but keeps duplicates out and preserves first-seen order.</summary>
    public static List<string> GenericArgsDistinct(SyntaxNode? node, string methodName, int argIndex = 0) => GenericArgs(node, methodName, argIndex).Distinct().ToList();

    public static bool Bool(ExpressionSyntax? expr, bool fallback = false) => expr switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.TrueLiteralExpression) => true,
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.FalseLiteralExpression) => false,
        _ => fallback,
    };

    public static int? Int(ExpressionSyntax? expr) => Number(expr)?.Value is { } v && v == decimal.Truncate(v) ? (int)v : null;

    /// <summary>
    /// Reduces a literal, a negated literal, a cast, or an <c>AscensionHelper.GetValueIfAscension(level, a, b)</c> call to a
    /// number. Returns null for anything else so the caller can try const resolution or fall back to raw text.
    /// </summary>
    public static NumberValue? Number(ExpressionSyntax? expr)
    {
        switch (expr)
        {
            case null: return null;
            case LiteralExpressionSyntax l when l.IsKind(SyntaxKind.NumericLiteralExpression):
                return new NumberValue { Value = ToDecimal(l.Token.Value), Raw = l.ToString() };
            case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.UnaryMinusExpression):
                var inner = Number(u.Operand);
                return inner?.Value is { } v ? new NumberValue { Value = -v, Raw = u.ToString() } : null;
            case ParenthesizedExpressionSyntax p: return Number(p.Expression);
            case CastExpressionSyntax c: return Number(c.Expression);
            case InvocationExpressionSyntax inv when inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "GetValueIfAscension" } && inv.ArgumentList.Arguments.Count == 3:
                var args = inv.ArgumentList.Arguments;
                var asc = Number(args[1].Expression);
                var normal = Number(args[2].Expression);
                if (asc is null || normal is null) return null;
                return new NumberValue { Value = normal.Value, Ascension = EnumName(args[0].Expression), AscensionValue = asc.Value, Raw = Compact(inv) };
            default: return null;
        }
    }

    private static decimal? ToDecimal(object? value) => value switch
    {
        int i => i,
        long l => l,
        decimal d => d,
        float f => (decimal)f,
        double d => (decimal)d,
        uint u => u,
        short s => s,
        byte b => b,
        _ => null,
    };

    /// <summary>String literal value, or null.</summary>
    public static string? Str(ExpressionSyntax? expr) => expr is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) ? l.Token.ValueText : null;

    /// <summary>Text of the <c>///</c> summary above a member, flattened, or null.</summary>
    public static string? DocComment(SyntaxNode member)
    {
        var lines = member.GetLeadingTrivia()
            .Where(t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.SingleLineCommentTrivia))
            .Select(t => t.ToString())
            .SelectMany(s => s.Split('\n'))
            .Select(l => l.Trim().TrimStart('/').Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("<summary>") && !l.StartsWith("</summary>"))
            .Select(l => Regex.Replace(l, "<[^>]+>", ""))
            .ToList();
        var text = string.Join(" ", lines).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>Flattens a switch expression into "pattern => value" strings, recursing into nested switches with a prefix.</summary>
    public static List<string> SwitchArms(SyntaxNode node)
    {
        var arms = new List<string>();
        foreach (var sw in node.DescendantNodesAndSelf().OfType<SwitchExpressionSyntax>().Where(s => !s.Ancestors().OfType<SwitchExpressionSyntax>().Any(a => node.Contains(a) && a != node)))
            Flatten(sw, "", arms);
        return arms;

        static void Flatten(SwitchExpressionSyntax sw, string prefix, List<string> into)
        {
            var subject = Compact(sw.GoverningExpression, 60);
            foreach (var arm in sw.Arms)
            {
                var pattern = prefix + subject + " is " + Compact(arm.Pattern, 60);
                if (arm.Expression is SwitchExpressionSyntax nested) Flatten(nested, pattern + ", ", into);
                else into.Add(pattern + " => " + Compact(arm.Expression, 80));
            }
        }
    }
}
