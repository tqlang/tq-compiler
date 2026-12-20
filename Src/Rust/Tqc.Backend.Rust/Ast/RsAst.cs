using Tqc.Core;

namespace Tqc.Backend.Rust.Ast;

// The part of the syntax of Rust that the backend writes. Every node that comes from the IR keeps the place of the Tq it came from
// (`Origin`): the printer records the line of each statement, to give the errors of `rustc` back to the source.

/// <summary>A crate: the items of `src/main.rs`.</summary>
public sealed record RsCrate(string Name, IReadOnlyList<RsItem> Items);

public abstract record RsItem;

public enum RsSelf { None, Ref, RefMut }

/// <summary>`fn name(&self, parameters) -> return { body }`.</summary>
public sealed record RsFn(string Name, IReadOnlyList<RsParam> Parameters, RsType? Return, RsBlock Body, bool IsPublic = false, SourceLocation? Origin = null, RsSelf Self = RsSelf.None) : RsItem;

public sealed record RsField(string Name, RsType Type);

/// <summary>`#[derive(...)] pub struct Name { fields }`.</summary>
public sealed record RsStruct(string Name, IReadOnlyList<RsField> Fields, IReadOnlyList<string> Derives, SourceLocation? Origin = null) : RsItem;

/// <summary>`impl Name { functions }` or, with a trait, `impl Trait for Name { functions }`.</summary>
public sealed record RsImpl(string TypeName, IReadOnlyList<RsFn> Functions, string? Trait = null) : RsItem;

public sealed record RsParam(string Name, RsType Type, bool IsMutable = false);

// ---- Types

public abstract record RsType;

/// <summary>A type by its path: `i32`, `bool`, `Point`.</summary>
public sealed record RsPathType(string Name) : RsType;

/// <summary>`[T; N]`</summary>
public sealed record RsArrayType(RsType Element, long Length) : RsType;

/// <summary>`()`</summary>
public sealed record RsUnitType : RsType;

/// <summary>`&T`, `&mut T`</summary>
public sealed record RsRefType(RsType Inner, bool IsMutable) : RsType;

// ---- Statements

public abstract record RsStmt(SourceLocation? Origin = null);

/// <summary>`let mut name: Type = value;` (the type and the value are optional: `let x;` waits for its value).</summary>
public sealed record RsLet(string Name, RsType? Type, RsExpr? Value, bool IsMutable, SourceLocation? Origin = null) : RsStmt(Origin);

/// <summary>`expression;`</summary>
public sealed record RsExprStmt(RsExpr Expression, SourceLocation? Origin = null) : RsStmt(Origin);

/// <summary>An expression that is the value of the block (no `;`).</summary>
public sealed record RsTail(RsExpr Expression, SourceLocation? Origin = null) : RsStmt(Origin);

// ---- Expressions

public abstract record RsExpr;

public sealed record RsBlock(IReadOnlyList<RsStmt> Statements) : RsExpr;

/// <summary>A literal as it is written: `1`, `1_i32`, `true`, `2.5_f64`.</summary>
public sealed record RsLit(string Text) : RsExpr;

/// <summary>A name or a path: `x`, `Math::sum`.</summary>
public sealed record RsName(string Name) : RsExpr;

public sealed record RsBinary(string Operator, RsExpr Left, RsExpr Right) : RsExpr;

/// <summary>`-x`, `!x`</summary>
public sealed record RsUnary(string Operator, RsExpr Operand) : RsExpr;

public sealed record RsCast(RsExpr Value, RsType Type) : RsExpr;

public sealed record RsCall(RsExpr Callee, IReadOnlyList<RsExpr> Arguments) : RsExpr;

/// <summary>`receiver.method(arguments)`</summary>
public sealed record RsMethodCall(RsExpr Receiver, string Method, IReadOnlyList<RsExpr> Arguments) : RsExpr;

public sealed record RsAssign(RsExpr Target, RsExpr Value) : RsExpr;

/// <summary>`target += value` and the like: <c>Operator</c> is `+=`.</summary>
public sealed record RsCompoundAssign(string Operator, RsExpr Target, RsExpr Value) : RsExpr;

/// <summary>`target.field`</summary>
public sealed record RsFieldAccess(RsExpr Target, string Name) : RsExpr;

/// <summary>`Type { a: 1, b: 2 }`</summary>
public sealed record RsStructLit(string Type, IReadOnlyList<(string Name, RsExpr Value)> Fields) : RsExpr;

public sealed record RsIndexExpr(RsExpr Target, RsExpr Index) : RsExpr;

/// <summary>`[value; N]`</summary>
public sealed record RsArrayRepeat(RsExpr Value, long Length) : RsExpr;

/// <summary>`[a, b, c]`</summary>
public sealed record RsArrayLit(IReadOnlyList<RsExpr> Elements) : RsExpr;

public sealed record RsIf(RsExpr Condition, RsBlock Then, RsExpr? Else) : RsExpr;

public sealed record RsWhile(RsExpr Condition, RsBlock Body, string? Label = null) : RsExpr;

/// <summary>`for pattern in iterable { body }`</summary>
public sealed record RsFor(string Pattern, RsExpr Iterable, RsBlock Body, string? Label = null) : RsExpr;

/// <summary>`'label: { ... }`: `break 'label` leaves it.</summary>
public sealed record RsLabeledBlock(string Label, RsBlock Body) : RsExpr;

public sealed record RsLoop(RsBlock Body, string? Label = null) : RsExpr;

public sealed record RsBreak(string? Label = null, RsExpr? Value = null) : RsExpr;
public sealed record RsContinue(string? Label = null) : RsExpr;
public sealed record RsReturn(RsExpr? Value) : RsExpr;

/// <summary>`a..b`, `a..=b`</summary>
public sealed record RsRange(RsExpr? From, RsExpr? To, bool Inclusive = false) : RsExpr;

/// <summary>`&x`, `&mut x`</summary>
public sealed record RsRef(RsExpr Operand, bool IsMutable) : RsExpr;

/// <summary>`println!("{}", a)`</summary>
public sealed record RsMacro(string Name, IReadOnlyList<RsExpr> Arguments) : RsExpr;
