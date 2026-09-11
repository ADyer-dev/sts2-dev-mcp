using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// Monster move selection. <c>GenerateMoveStateMachine</c> builds <c>MoveState</c>, <c>RandomBranchState</c> and
/// <c>ConditionalBranchState</c> objects, wires them with <c>FollowUpState</c>, <c>AddBranch</c> and <c>AddState</c>, and
/// returns the initial state. The decompiler nests assignments and casts freely
/// (<c>(RandomBranchState)(b.FollowUpState = (a.FollowUpState = new RandomBranchState("RAND")))</c>), so every state
/// reference is resolved by peeling parentheses, casts and assignments down to the creation or a local/field name
/// that was bound to one earlier in the method. Anything that does not resolve becomes a warning, never a guess.
/// </summary>
public sealed partial class CompendiumExtractor
{
    private static readonly HashSet<string> StateTypes = ["MoveState", "RandomBranchState", "ConditionalBranchState"];

    private static MonsterAi Ai(ParsedClass cls, MethodDeclarationSyntax machine, MonsterRecord record)
    {
        var ai = new MonsterAi();
        var states = new Dictionary<string, MonsterAiState>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var raws = new Dictionary<string, string>(StringComparer.Ordinal);
        var warn = new List<string>();

        string? IdOf(ExpressionSyntax? e)
        {
            switch (e)
            {
                case null: return null;
                case ParenthesizedExpressionSyntax p: return IdOf(p.Expression);
                case CastExpressionSyntax c: return IdOf(c.Expression);
                case AssignmentExpressionSyntax a: return IdOf(a.Right);
                case ObjectCreationExpressionSyntax oc when TypeName(oc.Type) is { } t && StateTypes.Contains(t):
                    return oc.ArgumentList?.Arguments.Select(x => Syntax.Str(x.Expression)).FirstOrDefault(s => s is not null);
                case IdentifierNameSyntax i: return names.GetValueOrDefault(i.Identifier.Text);
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m: return names.GetValueOrDefault(m.Name.Identifier.Text);
                // a spawn-time choice between states (_screamFirst ? a : b, idx switch { 0 => a, ... }) keeps every alternative
                case ConditionalExpressionSyntax c: return Alternatives([c.WhenTrue, c.WhenFalse]);
                case SwitchExpressionSyntax sw: return Alternatives(sw.Arms.Select(arm => arm.Expression));
                default: return null;
            }
        }

        string? Alternatives(IEnumerable<ExpressionSyntax> exprs)
        {
            var ids = exprs.Select(IdOf).ToList();
            return ids.All(x => x is not null) ? string.Join(" | ", ids.Distinct()) : null;
        }

        // pass 1: register every state object and bind the locals and fields it is stored in, in source order
        foreach (var node in machine.DescendantNodes())
        {
            switch (node)
            {
                case ObjectCreationExpressionSyntax oc when TypeName(oc.Type) is { } t && StateTypes.Contains(t):
                    {
                        var id = IdOf(oc);
                        if (id is null) { warn.Add($"state without a literal id: {Syntax.Compact(oc, 120)}"); break; }
                        var st = states[id] = new MonsterAiState { Id = id, Kind = t == "MoveState" ? "move" : t == "RandomBranchState" ? "random" : "conditional" };
                        if (st.Kind != "move") st.Branches = [];
                        foreach (var init in oc.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>() ?? [])
                            ApplyMember(st, init, IdOf, warn);
                        break;
                    }
                case VariableDeclaratorSyntax { Initializer.Value: var init } v when IdOf(init) is { } id:
                    names[v.Identifier.Text] = id; raws[v.Identifier.Text] = Syntax.Compact(init, 160); break;
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax li } a when IdOf(a.Right) is { } id:
                    names[li.Identifier.Text] = id; break;
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } lm } a when IdOf(a.Right) is { } id:
                    names[lm.Name.Identifier.Text] = id; break;
            }
        }

        // pass 2: edges, branches and the initial state
        foreach (var node in machine.DescendantNodes())
        {
            switch (node)
            {
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.Text: "FollowUpState" or "FollowUpStateId" or "MustPerformOnceBeforeTransitioning" } lm } a:
                    {
                        var owner = IdOf(lm.Expression);
                        if (owner is null || !states.TryGetValue(owner, out var st)) { warn.Add($"unresolved owner in {Syntax.Compact(a, 120)}"); break; }
                        ApplyMember(st, a, IdOf, warn);
                        break;
                    }
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "AddBranch" or "AddState" } call } inv:
                    {
                        var args = inv.ArgumentList.Arguments.Select(x => x.Expression).ToList();
                        // animation state machines share the AddBranch name but take a string id first
                        if (args.Count == 0 || Syntax.Str(args[0]) is not null) break;
                        var owner = IdOf(call.Expression);
                        if (owner is null || !states.TryGetValue(owner, out var st) || st.Kind == "move") { warn.Add($"unresolved receiver in {Syntax.Compact(inv, 120)}"); break; }
                        var target = IdOf(args[0]);
                        if (target is null) { warn.Add($"unresolved branch target in {Syntax.Compact(inv, 120)}"); break; }
                        var branch = new MonsterAiBranch { State = target };
                        if (call.Name.Identifier.Text == "AddState")
                            branch.Condition = args.Count > 1 ? Syntax.Compact(LambdaBody(args[1]), 200) : null;
                        else
                            Branch(branch, args.Skip(1).ToList(), warn, inv);
                        (st.Branches ??= []).Add(branch);
                        break;
                    }
                case ObjectCreationExpressionSyntax oc when TypeName(oc.Type) == "MonsterMoveStateMachine":
                    {
                        var args = oc.ArgumentList?.Arguments.Select(x => x.Expression).ToList() ?? [];
                        ai.InitialState = args.Count > 1 ? IdOf(args[1]) : null;
                        if (ai.InitialState is null) warn.Add($"unresolved initial state in {Syntax.Compact(oc, 120)}");
                        else if (ai.InitialState.Contains(" | ", StringComparison.Ordinal))
                            ai.InitialStateRaw = args[1] is IdentifierNameSyntax init && raws.TryGetValue(init.Identifier.Text, out var raw) ? raw : Syntax.Compact(args[1], 160);
                        break;
                    }
            }
        }

        // overrides: hooks elsewhere in the class that force a state, e.g. queen enraging when the amalgam dies
        foreach (var inv in cls.Decl.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = inv.Expression switch
            {
                IdentifierNameSyntax i => i.Identifier.Text,
                MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                _ => null,
            };
            if (name is not ("SetMoveImmediate" or "ForceCurrentState")) continue;
            if (inv.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } owner && owner == machine) continue;
            var arg = inv.ArgumentList.Arguments.FirstOrDefault()?.Expression;
            var ov = new MonsterAiOverride
            {
                Method = inv.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text
                    ?? inv.Ancestors().OfType<PropertyDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?",
                State = IdOf(arg),
                Condition = inv.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault() is { } ifs ? Syntax.Compact(ifs.Condition, 200) : null,
                Raw = Syntax.Compact(inv, 160),
            };
            if (ov.State is null) warn.Add($"unresolved override state in {ov.Raw}");
            (ai.Overrides ??= []).Add(ov);
        }

        ai.States = states.Values.ToList();
        if (ai.States.Count == 0) warn.Add("no states found in GenerateMoveStateMachine");
        foreach (var w in warn) record.Warn("ai: " + w);
        return ai;
    }

    /// <summary>Applies an initializer or assignment to a state's FollowUpState, FollowUpStateId or MustPerformOnce members.</summary>
    private static void ApplyMember(MonsterAiState st, AssignmentExpressionSyntax a, Func<ExpressionSyntax?, string?> idOf, List<string> warn)
    {
        var member = a.Left switch { IdentifierNameSyntax i => i.Identifier.Text, MemberAccessExpressionSyntax m => m.Name.Identifier.Text, _ => "" };
        switch (member)
        {
            case "FollowUpState":
                st.FollowUp = idOf(a.Right);
                if (st.FollowUp is null) warn.Add($"unresolved FollowUpState in {Syntax.Compact(a, 120)}");
                break;
            case "FollowUpStateId":
                st.FollowUp = Syntax.Str(a.Right);
                if (st.FollowUp is null) warn.Add($"unresolved FollowUpStateId in {Syntax.Compact(a, 120)}");
                break;
            case "MustPerformOnceBeforeTransitioning":
                st.MustPerformOnce = Syntax.Bool(a.Right);
                break;
        }
    }

    /// <summary>
    /// AddBranch overloads after the state: ints before a MoveRepeatType are a cooldown; without one, a single int is
    /// the CanRepeatXTimes count and two ints are cooldown then count; a trailing float or lambda is the weight.
    /// </summary>
    private static void Branch(MonsterAiBranch b, List<ExpressionSyntax> args, List<string> warn, SyntaxNode source)
    {
        var ints = new List<int>();
        foreach (var arg in args)
        {
            if (Syntax.EnumName(arg) is { } repeat && arg is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "MoveRepeatType" } })
            {
                b.Repeat = repeat;
                if (ints.Count > 0) b.Cooldown = ints[0];
                ints.Clear();
            }
            else if (arg is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NumericLiteralExpression))
            {
                var text = lit.Token.Text;
                if (text.EndsWith('f') || text.EndsWith('F') || text.Contains('.')) b.Weight = Syntax.Number(lit)?.Value;
                else if (Syntax.Int(lit) is { } n) ints.Add(n);
            }
            else if (arg is LambdaExpressionSyntax lambda)
            {
                var body = LambdaBody(lambda);
                if (body is LiteralExpressionSyntax l2 && Syntax.Number(l2)?.Value is { } v) b.Weight = v;
                else b.WeightRaw = Syntax.Compact(body, 200);
            }
            else warn.Add($"unrecognised AddBranch argument {Syntax.Compact(arg, 80)} in {Syntax.Compact(source, 120)}");
        }
        if (ints.Count == 1 && b.Repeat is null) { b.Repeat = "CanRepeatXTimes"; b.MaxTimes = ints[0]; }
        else if (ints.Count == 2 && b.Repeat is null) { b.Cooldown = ints[0]; b.Repeat = "CanRepeatXTimes"; b.MaxTimes = ints[1]; }
        else if (ints.Count > 0) warn.Add($"unplaced int arguments in {Syntax.Compact(source, 120)}");
        b.Repeat ??= "CanRepeatForever";
        if (b.Weight is null && b.WeightRaw is null) b.Weight = 1;
    }

    private static SyntaxNode LambdaBody(ExpressionSyntax e) => e is LambdaExpressionSyntax { Body: var body } ? body : e;

    private static string? TypeName(TypeSyntax t) => t switch
    {
        IdentifierNameSyntax i => i.Identifier.Text,
        GenericNameSyntax g => g.Identifier.Text,
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        _ => null,
    };

    /// <summary>One-line reading of the graph using localized move names; built after localization is joined.</summary>
    private static string AiSummary(MonsterRecord m)
    {
        var ai = m.Ai!;
        var titles = m.Moves.Where(mv => mv.Title is not null).ToDictionary(mv => mv.StateId, mv => mv.Title!, StringComparer.Ordinal);
        string Label(string id) => titles.TryGetValue(id, out var t) ? $"{t} [{id}]" : id;
        var parts = new List<string> { $"start {ai.InitialState ?? "?"}{(ai.InitialStateRaw is null ? "" : $" (by {ai.InitialStateRaw})")}" };
        foreach (var st in ai.States)
        {
            switch (st.Kind)
            {
                case "move":
                    if (st.FollowUp is not null) parts.Add($"{Label(st.Id)} -> {st.FollowUp}{(st.MustPerformOnce ? " (must perform once)" : "")}");
                    break;
                case "random":
                    parts.Add($"{st.Id} -> " + string.Join(" | ", (st.Branches ?? []).Select(b =>
                    {
                        var notes = new List<string> { "w=" + (b.WeightRaw ?? b.Weight?.ToString() ?? "1") };
                        if (b.Repeat is not null and not "CanRepeatForever") notes.Add(b.Repeat switch
                        {
                            "CannotRepeat" => "no repeat",
                            "UseOnlyOnce" => "once",
                            "CanRepeatXTimes" => $"max {b.MaxTimes}x",
                            _ => b.Repeat,
                        });
                        if (b.Cooldown is { } cd) notes.Add($"cooldown {cd}");
                        return $"{Label(b.State)} ({string.Join(", ", notes)})";
                    })));
                    break;
                case "conditional":
                    parts.Add($"{st.Id} -> " + string.Join(" | ", (st.Branches ?? []).Select(b => b.Condition is null ? Label(b.State) : $"{Label(b.State)} if {b.Condition}")));
                    break;
            }
        }
        foreach (var ov in ai.Overrides ?? [])
            parts.Add($"override in {ov.Method}: -> {ov.State ?? "?"}{(ov.Condition is null ? "" : " if " + ov.Condition)}");
        return string.Join("; ", parts);
    }
}
