using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Core.AST;

public sealed class CvoloSourcePrinter
{
	private readonly Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>>? _callArguments;
	private readonly Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?>? _constructorArguments;

	public CvoloSourcePrinter()
	{
	}

	private CvoloSourcePrinter(Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>> callArguments, Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?> constructorArguments)
	{
		_callArguments = callArguments;
		_constructorArguments = constructorArguments;
	}

	public static string Print(SyntaxNode node, int indent = 0)
	{
		return new CvoloSourcePrinter().PrintNode(node, indent);
	}

	/// <summary>
	/// Prints the lowered inspection view with the bound effective argument lists,
	/// without inserting generated arguments into parser-published syntax.
	/// </summary>
	public static string PrintLowered(SyntaxNode node, Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>> callArguments, Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?> constructorArguments)
	{
		return new CvoloSourcePrinter(callArguments, constructorArguments).PrintNode(node);
	}

	private string PrintNode(SyntaxNode node, int indent = 0)
	{
		var ind = new string(' ', indent * 4);
		switch (node)
		{
			case CompilationUnitSyntax c:
				var usings = string.Join("", c.Usings.Select(u => PrintNode(u, indent)));
				var nsd = c.NamespaceDeclaration != null ? PrintNode(c.NamespaceDeclaration, indent) : "";
				var members = string.Join("\n", c.Members.Select(m => PrintNode(m, indent)));
				return $"{usings}{nsd}{members}";

			case UsingDirectiveSyntax u:
				if (u.IsAlias)
					return $"{ind}using {u.AliasName} = {u.NamespaceName};\n";
				return $"{ind}{(u.IsExposed ? "expose " : "")}using {u.NamespaceName};\n";

			case NamespaceDeclarationSyntax ns:
				var nsUsings = string.Join("", ns.Usings.Select(u => PrintNode(u, indent + 1)));
				var nsMembers = string.Join("\n", ns.Members.Select(m => PrintNode(m, indent + 1)));
				return $"{ind}namespace {ns.Name};\n{nsUsings}{nsMembers}\n";

			case AttributeSyntax attr:
				var attrArgs = attr.Arguments.Count == 0
					? ""
					: "(" + string.Join(", ", attr.Arguments.Select((arg, i) =>
					{
						var argName = attr.ArgumentNames is { } names ? names.ElementAtOrDefault(i) : null;
						return argName is null ? PrintNode(arg) : $"{argName}: {PrintNode(arg)}";
					})) + ")";
				return $"{ind}[{attr.Name}{attrArgs}]";

			case FunctionDeclarationSyntax f:
				var fAttrs = PrintAttributes(f.Attributes, indent);
				var fGenerics = f.GenericParameters.Count > 0 ? $"<{string.Join(", ", f.GenericParameters)}>" : "";
				var fParms = string.Join(", ", f.Parameters.Select(PrintNode));
				var fBody = f.Body != null ? $" {PrintNode(f.Body, indent)}" : ";\n";
				var fPrefix = f.CallingConvention is not null
					? $"unsafe \"{f.CallingConvention}\" "
					: f.Modifier is not null ? $"{f.Modifier.ToString()!.ToLowerInvariant()} " : "";
				var fBuiltin = f.IsBuiltin ? "builtin " : "";
				var fDot = f.IsAssociated ? "." : " ";
				var fWhere = WhereClauses(f.GenericParameters, f.GenericParameterConstraints, f.GenericParameterDefaults);
				return $"{fAttrs}\n{ind}{fBuiltin}{fPrefix}{f.ReturnType}{fDot}{f.Name}{fGenerics}({fParms}){fWhere}{fBody}";

			case ExternDeclarationSyntax ed:
				var edParms = string.Join(", ", ed.Parameters.Select(PrintNode)) + (ed.IsVariadic ? ", ..." : "");
				return $"{ind}extern {ed.ReturnType} {ed.Name}({edParms});\n";

			case ParameterSyntax p:
				var parameterDefault = p.DefaultValue is null ? string.Empty : $" = {PrintNode(p.DefaultValue)}";
				return $"{p.Type} {p.Name}{parameterDefault}";

			case StructFieldSyntax sf:
				return $"{sf.Type} {sf.Name};\n";

			case ExtensionDeclarationSyntax ext:
				var extGenerics = Generics(ext.GenericParameters);
				var extConform = ext.ConformsTo != null ? $" : {ext.ConformsTo}" : "";
				var extWhere = WhereClauses(ext.GenericParameters, ext.GenericParameterConstraints, ext.GenericParameterDefaults);
				var extConstructors = string.Join("\n", ext.Constructors.Select(c => PrintNode(c, indent + 1)));
				var extDestructors = string.Join("\n", ext.Destructors.Select(d => PrintNode(d, indent + 1)));
				var extOperators = string.Join("\n", ext.Operators.Select(o => PrintNode(o, indent + 1)));
				var extMethods = string.Join("\n", ext.Methods.Select(m => PrintNode(m, indent + 1)));
				var extAll = string.Join("\n", new[] { extConstructors, extDestructors, extMethods, extOperators }.Where(s => s.Length > 0));
				return $"\n{ind}extension {ext.ExtendedTypeName}{extGenerics}{extConform}{extWhere} {{\n{extAll}\n{ind}}}";

			case StructDeclarationSyntax st:
				var stFields = string.Join("", st.Fields.Select(f => $"{ind}    {PrintNode(f)}"));
				var stWhere = WhereClauses(st.GenericParameters, st.GenericParameterConstraints, st.GenericParameterDefaults);
				return $"{PrintAttributes(st.Attributes, indent)}\n{ind}{(st.IsBuiltin ? "builtin " : "")}struct {st.Name}{Generics(st.GenericParameters)}{(st.EmbeddedType != null ? $" embed {st.EmbeddedType}" : "")}{stWhere} {{\n{stFields}{ind}}}\n";

			case ProtocolDeclarationSyntax proto:
				var protoMembers = string.Join("", proto.Members.Select(pm => $"{ind}    {pm.ReturnType} {pm.Name}({string.Join(", ", pm.Parameters.Select(PrintNode))});\n"));
				var protoBases = proto.Bases is { Count: > 0 } ? $" : {string.Join(", ", proto.Bases)}" : "";
				var protoFor = proto.Constraint is not null ? $" for {proto.Constraint}" : "";
				return $"{PrintAttributes(proto.Attributes, indent)}\n{ind}protocol {proto.Name}{Generics(proto.GenericParameters)}{protoBases}{protoFor} {{\n{protoMembers}{ind}}}\n";

			case InterfaceDeclarationSyntax ifc:
				var ifcMembers = string.Join("", ifc.Members.Select(im => $"{ind}    {im.ReturnType} {im.Name}({string.Join(", ", im.Parameters.Select(PrintNode))});\n"));
				var ifcBases = ifc.Bases is { Count: > 0 } ? $" : {string.Join(", ", ifc.Bases)}" : "";
				var ifcFor = ifc.Constraint is not null ? $" for {ifc.Constraint}" : "";
				return $"{PrintAttributes(ifc.Attributes, indent)}\n{ind}interface {ifc.Name}{Generics(ifc.GenericParameters)}{ifcBases}{ifcFor} {{\n{ifcMembers}{ind}}}\n";

			case ProtocolMethodDeclarationSyntax pm:
				return $"{pm.ReturnType} {pm.Name}({string.Join(", ", pm.Parameters.Select(PrintNode))});\n";

			case InterfaceMethodDeclarationSyntax im:
				return $"{im.ReturnType} {im.Name}({string.Join(", ", im.Parameters.Select(PrintNode))});\n";

			case ConstructorDeclarationSyntax ctor:
				var ctorInit = (_constructorArguments?.Invoke(ctor) ?? ctor.ConstructorArguments) is { } cargs && cargs.Count > 0
					? $" : {ctor.StructName}({string.Join(", ", cargs.Select(PrintNode))})"
					: "";
				return $"{PrintAttributes(ctor.Attributes, indent)}\n{ind}{(ctor.IsBuiltin ? "builtin " : "")}{ctor.StructName}({string.Join(", ", ctor.Parameters.Select(PrintNode))}){ctorInit}{(ctor.IsDeclarationOnly ? ";" : $" {PrintNode(ctor.Body, indent)}")}";

			case DestructorDeclarationSyntax dtor:
				return $"{PrintAttributes(dtor.Attributes, indent)}\n{ind}{(dtor.IsBuiltin ? "builtin " : "")}~{dtor.StructName}(){(dtor.IsDeclarationOnly ? ";" : $" {PrintNode(dtor.Body, indent)}")}";

			case OperatorDeclarationSyntax op:
				var opVis = op.SyntacticVisibility is null ? "" : $"{op.Visibility.ToString().ToLowerInvariant()} ";
				var opBody = op.Body != null ? $" {PrintNode(op.Body, indent)}" : ";\n";
				return $"{PrintAttributes(op.Attributes, indent)}\n{ind}{opVis}{op.ReturnType} operator {op.Operator}({string.Join(", ", op.Parameters.Select(PrintNode))}){opBody}";


			case BlockStatementSyntax b:
				var stmts = string.Join("", b.Statements.Select(s => PrintNode(s, indent + 1)));
				return $"{{\n{stmts}{ind}}}\n";

			case LabeledBlockStatementSyntax lb:
				return $"{ind}{lb.Label}: {PrintNode(lb.Body, indent)}";

			case ExpressionStatementSyntax e:
				return $"{ind}{PrintNode(e.Expression)};\n";

			case ReturnStatementSyntax r:
				return $"{ind}return{(r.Expression != null ? " " + PrintNode(r.Expression) : "")};\n";

			case VariableDeclarationSyntax v:
				var declWord = v.IsMutable && !v.IsBareTyped ? "var" : "val";
				var typeStr = v.Type != null ? $" {v.Type}" : "";
				var initStr = v.Initializer != null ? $" = {PrintNode(v.Initializer)}" : "";
				return $"{ind}{declWord}{typeStr} {v.Name}{initStr};\n";

			case IfStatementSyntax ifSt:
				var elsePart = ifSt.ElseClause is { } elseClause ? $"else {PrintNode(elseClause.Body, indent)}" : "";
				return $"{ind}if ({PrintNode(ifSt.Condition)}) {PrintNode(ifSt.ThenStatement, indent)}{elsePart}";

			case ElseClauseSyntax elseCl:
				return $"else {PrintNode(elseCl.Body, indent)}";

			case WhileStatementSyntax w:
				return $"{ind}{(w.Label is not null ? $"{w.Label}: " : "")}while ({PrintNode(w.Condition)}) {PrintNode(w.Body, indent)}";

			case ForStatementSyntax forSt:
				var forInit = forSt.Initializer is { } initDecl
					? $"{(initDecl.IsMutable && !initDecl.IsBareTyped ? "var" : "val")}{(initDecl.Type != null ? $" {initDecl.Type}" : "")} {initDecl.Name}{(initDecl.Initializer != null ? $" = {PrintNode(initDecl.Initializer)}" : "")}"
					: "";
				return $"{ind}{(forSt.Label is not null ? $"{forSt.Label}: " : "")}for ({forInit}; {PrintNode(forSt.Condition)}; {PrintNode(forSt.Increment)}) {PrintNode(forSt.Body, indent)}";

			case ForEachStatementSyntax fe:
				var feDecl = fe.BindingKind == ForEachVariableKind.Var ? "var" : fe.BindingKind == ForEachVariableKind.RefVar ? "refvar" : "val";
				var feType = fe.ExplicitItemType != null ? $" {fe.ExplicitItemType}" : "";
				return $"{ind}{(fe.Label is not null ? $"{fe.Label}: " : "")}foreach ({feDecl}{feType} {fe.ItemName} in {PrintNode(fe.Collection)}) {PrintNode(fe.Body, indent)}";

			case UnsafeBlockStatementSyntax ub:
				return $"{ind}unsafe {PrintNode(ub.Body, indent)}";

			case DeferStatementSyntax df:
				return $"{ind}defer {PrintNode(df.Body, indent)}";

			case CallExpressionSyntax call:
				var callGenerics = call.TypeArguments.Count > 0 ? $"<{string.Join(", ", call.TypeArguments)}>" : "";
				var args = string.Join(", ", (_callArguments?.Invoke(call) ?? call.Arguments).Select(PrintNode));
				return $"{call.FunctionName}{callGenerics}({args})";

			case StringLiteralExpressionSyntax str:
				return $"\"{str.Value.Replace("\n", "\\n")}\"";

			case CharacterLiteralExpressionSyntax chr:
				return $"'{chr.Value}'";

			case IntegerLiteralExpressionSyntax i:
				return i.Value.ToString();

			case DoubleLiteralExpressionSyntax d:
				return d.Value.ToString();

			case BooleanLiteralExpressionSyntax bl:
				return bl.Value ? "true" : "false";

			case NullLiteralExpressionSyntax:
				return "null";

			case IdentifierExpressionSyntax id:
				return id.Name;

			case MemberAccessExpressionSyntax m:
				return $"{PrintNode(m.Expression)}.{m.MemberName}";

			case IndexExpressionSyntax idx:
				return $"{PrintNode(idx.Left)}[{PrintNode(idx.Index)}]";

			case BorrowExpressionSyntax bw:
				return $"ref {PrintNode(bw.Expression)}";

			case HeapAllocationExpressionSyntax hp:
				return $"heap {PrintNode(hp.Expression)}";

			case HeapArrayAllocationExpressionSyntax hpa:
				return $"heap {hpa.ElementTypeName}[{PrintNode(hpa.CountExpression)}]";

			case ArrayInitializationExpressionSyntax ai:
				return $"[{string.Join(", ", ai.Elements.Select(PrintNode))}]";

			case ArrayReplicationExpressionSyntax ar:
				return $"[{PrintNode(ar.Value)}; {PrintNode(ar.Count)}]";

			case MemberInitializerSyntax mi:
				return $"{mi.MemberName}: {PrintNode(mi.Expression)}";

			case StructInitializationExpressionSyntax si:
				// Both accepted braced spellings print canonically as field = value.
				// Parenthesized contextual initializers remain colon-only.
				var siInits = string.Join(", ", si.Initializers.Select(i => $"{i.MemberName} = {PrintNode(i.Expression)}"));
				return $"{si.StructTypeName} {{ {siInits} }}";

			case ParenthesizedStructInitializerExpressionSyntax psi:
				var psiInits = string.Join(", ", psi.Initializers.Select(i => $"{i.MemberName}: {PrintNode(i.Expression)}"));
				return $"({psiInits})";

			case BinaryExpressionSyntax bin:
				return $"{PrintNode(bin.Left)} {bin.Operator} {PrintNode(bin.Right)}";

			case UnaryExpressionSyntax un:
				return $"{un.Operator}{PrintNode(un.Operand)}";

			case TernaryExpressionSyntax tn:
				return $"{PrintNode(tn.Condition)} ? {PrintNode(tn.ThenExpression)} : {PrintNode(tn.ElseExpression)}";

			case CoalesceExpressionSyntax co:
				return $"{PrintNode(co.Left)} ?? {PrintNode(co.Right)}";

			case OptionalChainExpressionSyntax oc:
				var ocArguments = oc.Arguments is null ? "" : $"({string.Join(", ", oc.Arguments.Select(PrintNode))})";
				return $"{PrintNode(oc.Receiver)}?.{oc.MemberName}{ocArguments}";

			case IsPatternExpressionSyntax ip:
				return $"{PrintNode(ip.Operand)} is {ip.VariantName}{(ip.BoundName != null ? $" {ip.BoundName}" : "")}";

			case VoidLiteralExpressionSyntax:
				return "void";

			case DefaultExpressionSyntax dfl:
				return dfl.TypeName is null ? "default" : $"default({dfl.TypeName})";

			case NameofExpressionSyntax nf:
				return $"nameof({PrintNode(nf.Argument)})";

			case TypeofExpressionSyntax tf:
				return $"typeof({tf.TypeName})";

			case SizeofExpressionSyntax sof:
				return $"sizeof<{sof.TypeName}>()";

			case AlignofExpressionSyntax aof:
				return $"alignof<{aof.TypeName}>()";

			case OffsetofExpressionSyntax oof:
				return $"offsetof<{oof.TypeName}>({string.Join(".", oof.Members.Select(member => member.Name))})";

			case InterpolatedStringExpressionSyntax istr:
				return istr.RawText;

			case GlobalVariableDeclarationSyntax g:
				var gWord = g.IsMutable ? "global var" : "global";
				var gInit = g.Initializer != null ? $" = {PrintNode(g.Initializer)}" : "";
				return $"{ind}{gWord} {g.Type} {g.Name}{gInit};\n";

			case UnionDeclarationSyntax ud:
				var udFields = string.Join("", ud.Fields.Select(uf => $"{ind}    {PrintNode(uf)}"));
				var udWhere = WhereClauses(ud.GenericParameters, ud.GenericParameterConstraints, ud.GenericParameterDefaults);
				return $"{PrintAttributes(ud.Attributes, indent)}\n{ind}{(ud.IsBuiltin ? "builtin " : "")}{(ud.IsUnsafe ? "unsafe " : "")}union {ud.Name}{Generics(ud.GenericParameters)}{udWhere} {{\n{udFields}{ind}}}\n";

			case UnionFieldSyntax uf:
				return $"{uf.Type} {uf.Name};\n";

			case EnumDeclarationSyntax en:
				var storage = en.StorageType != null ? $" : {en.StorageType}" : "";
				var variants = string.Join(", ", en.Variants.Select(v => v.Value != null ? $"{v.Name} = {PrintNode(v.Value)}" : v.Name));
				return $"\n{ind}{(en.IsBuiltin ? "builtin " : "")}enum {en.Name}{storage} {{ {variants} }}\n";

			case EnumVariantDeclarationSyntax ev:
				return ev.Value != null ? $"{ev.Name} = {PrintNode(ev.Value)}" : ev.Name;

			case TypeAliasDeclarationSyntax ta:
				return $"{ind}alias {ta.Name}{Generics(ta.GenericParameters)} = {ta.Type};\n";

			case DelegateDeclarationSyntax dd:
				var ddNative = dd.IsNative ? $"unsafe \"{dd.CallingConvention}\" " : "";
				var ddVisibility = dd.SyntacticVisibility is null ? "" : $"{dd.Visibility.ToString().ToLowerInvariant()} ";
				var ddParms = string.Join(", ", dd.Parameters.Select(PrintNode));
				return $"{ind}{ddVisibility}{ddNative}delegate {dd.ReturnType} {dd.Name}{Generics(dd.GenericParameters)}({ddParms});\n";

			case DelegateBlockDeclarationSyntax db:
				var dbMembers = string.Join("", db.Delegates.Select(d =>
				{
					var visibility = d.SyntacticVisibility is null ? "" : $"{d.Visibility.ToString().ToLowerInvariant()} ";
					var parms = string.Join(", ", d.Parameters.Select(PrintNode));
					return $"{ind}    {visibility}delegate {d.ReturnType} {d.Name}{Generics(d.GenericParameters)}({parms});\n";
				}));
				return $"{ind}unsafe \"{db.CallingConvention}\" {{\n{dbMembers}{ind}}}\n";

			case SwitchStatementSyntax sw:
				var swCases = string.Join("", sw.Cases.Select(sc => $"{ind}    case {(sc.IsDefault ? "default" : sc.VariableName != null ? $"{sc.VariantName} {sc.VariableName}" : sc.VariantName)}:\n{string.Join("", sc.Body.Select(s => PrintNode(s, indent + 2)))}"));
				return $"{ind}switch ({PrintNode(sw.Expression)}) {{\n{swCases}{ind}}}\n";

			case SwitchCaseSyntax swc:
				return $"{ind}case {(swc.IsDefault ? "default" : swc.VariableName != null ? $"{swc.VariantName} {swc.VariableName}" : swc.VariantName)}:\n{string.Join("", swc.Body.Select(s => PrintNode(s, indent + 1)))}";

			case TryStatementSyntax t:
				var catchStr = string.Join("", t.CatchClauses.Select(c =>
				{
					var clausesBodyStr = string.Join("", c.Body.Statements.Select(s => PrintNode(s, indent + 2)));
					var patternStr = c.IsBare
						? " {"
						: c.VariantName != null
							? c.ErrorTypeName + "." + c.VariantName + ") {"
							: c.BindingName != null
								? $"{c.ErrorTypeName} {c.BindingName}) {{"
								: $"{c.ErrorTypeName}) {{";
					return $"{ind}    catch ({patternStr}\n{clausesBodyStr}{ind}    }}\n";
				}));
				var tryBodyStr = string.Join("", t.Body.Statements.Select(s => PrintNode(s, indent + 1)));
				var finallyStr = t.FinallyBody is { } finallyBody
					? $"{ind}finally {{\n{string.Join("", finallyBody.Statements.Select(s => PrintNode(s, indent + 1)))}{ind}}}\n"
					: "";
				return $"{ind}try {{\n{tryBodyStr}{ind}}} {catchStr}{finallyStr}\n";

			case CatchClauseSyntax cc:
				var ccPattern = cc.IsBare
					? ""
					: cc.VariantName != null
						? cc.ErrorTypeName + "." + cc.VariantName
						: cc.BindingName != null
							? $"{cc.ErrorTypeName} {cc.BindingName}"
							: cc.ErrorTypeName ?? "";
				return $"{ind}catch ({ccPattern}) {PrintNode(cc.Body, indent)}";

			case CatchExpressionSyntax cExpr:
				return $"{PrintNode(cExpr.Operand)} catch {(cExpr.Lambda != null ? $"({cExpr.Lambda.ErrorName}) => {PrintNode(cExpr.Lambda.Body, indent)}" : PrintNode(cExpr.Fallback!))}";

			case CatchLambdaExpressionSyntax clb:
				return $"({clb.ErrorName}) => {PrintNode(clb.Body)}";

			case LambdaExpressionSyntax lam:
				var lamMode = lam.CaptureMode switch
				{
					LambdaCaptureMode.Move => "move ",
					LambdaCaptureMode.Ref => "ref ",
					LambdaCaptureMode.RefVar => "refvar ",
					_ => "",
				};
				var lamParms = string.Join(", ", lam.Parameters.Select(PrintNode));
				var lamBody = lam.BlockBody is not null ? PrintNode(lam.BlockBody) : PrintNode(lam.ExpressionBody!);
				return $"{lamMode}({lamParms}) => {lamBody}";

			case LambdaParameterSyntax lp:
				return lp.ExplicitType != null ? $"{lp.ExplicitType} {lp.Name}" : lp.Name;

			case BreakStatementSyntax brk:
				return brk.TargetLabel is not null ? $"{ind}break {brk.TargetLabel};\n" : $"{ind}break;\n";

			case ContinueStatementSyntax cont:
				return cont.Label is not null ? $"{ind}continue {cont.Label};\n" : $"{ind}continue;\n";

			case ExternBlockSyntax exb:
				var exbFns = string.Join("", exb.Functions.Select(fn =>
				{
					var fnParms = string.Join(", ", fn.Parameters.Select(PrintNode)) + (fn.IsVariadic ? ", ..." : "");
					var visibility = fn.SyntacticVisibility is null ? "" : $"{fn.Visibility.ToString().ToLowerInvariant()} ";
					return $"{ind}    {visibility}{fn.ReturnType} {fn.Name}({fnParms});\n";
				}));
				return $"{PrintAttributes(exb.Attributes, indent)}\n{ind}extern {(exb.CallingConvention != null ? $"{exb.CallingConvention} " : "")}{{\n{exbFns}{ind}}}\n";

			case ExternBlockFunctionSyntax exbf:
				var exbfParms = string.Join(", ", exbf.Parameters.Select(PrintNode)) + (exbf.IsVariadic ? ", ..." : "");
				var exbfVisibility = exbf.SyntacticVisibility is null ? "" : $"{exbf.Visibility.ToString().ToLowerInvariant()} ";
				return $"{ind}{exbfVisibility}{exbf.ReturnType} {exbf.Name}({exbfParms});\n";

			case ExposeExternBlockSyntax expeb:
				var expebFns = string.Join("", expeb.Functions.Select(fn => PrintNode(fn, indent + 1)));
				return $"{PrintAttributes(expeb.Attributes, indent)}\n{ind}expose extern {(expeb.CallingConvention != null ? $"{expeb.CallingConvention} " : "")}{{\n{expebFns}{ind}}}\n";

			case AsmOperandSyntax aop:
				return $"[{aop.Constraint}]({PrintNode(aop.Expression)})";

			case AsmExpressionSyntax asm:
				var asmFlags = new List<string>();
				if (asm.Options.HasFlag(AsmOptions.Volatile)) asmFlags.Add("volatile");
				if (asm.Options.HasFlag(AsmOptions.AlignStack)) asmFlags.Add("alignstack");
				if (asm.Options.HasFlag(AsmOptions.Intel)) asmFlags.Add("intel");
				var asmFlagsStr = asmFlags.Count > 0 ? string.Join(" ", asmFlags) + " " : "";
				return $"asm {asmFlagsStr}\"{asm.Template}\"{(asm.Operands.Count > 0 ? $" {string.Join(" ", asm.Operands.Select(PrintNode))}" : "")}";

			default:
				return node?.ToString() ?? "";
		}
	}

	private string PrintAttributes(IReadOnlyList<AttributeSyntax>? attributes, int indent)
	{
		if (attributes is null || attributes.Count == 0) return "";
		return string.Join("\n", attributes.Select(x => PrintNode(x, indent)));
	}

	private static string Generics(IReadOnlyList<string>? parameters)
	{
		if (parameters is null || parameters.Count == 0) return "";
		return $"<{string.Join(", ", parameters)}>";
	}

	private static string WhereClauses(
		IReadOnlyList<string> parameters,
		IReadOnlyDictionary<string, List<string>> constraints,
		IReadOnlyDictionary<string, string> defaults)
	{
		var clauses = new List<string>();
		foreach (var parameter in parameters)
		{
			if (constraints.TryGetValue(parameter, out var bounds) && bounds.Count > 0)
				clauses.Add($" where {parameter} : {string.Join(", ", bounds)}");
			if (defaults.TryGetValue(parameter, out var defaultValue) && !string.IsNullOrWhiteSpace(defaultValue))
				clauses.Add($" where default {parameter} : {defaultValue}");
		}

		return string.Concat(clauses);
	}
}
