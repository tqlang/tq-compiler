using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;
using Tqc.Syntax;
using Tqc.Syntax.Nodes;
using Tqc.Syntax.Nodes.TypeModifiers;

namespace Tqc.Semantics;

public static class TreeLower
{
    public static TqNamespace ParseNamespace(SyntaxNamespaceContainer namespaceContainer)
    {
        var ctx = new STContext();

        var namespaces = namespaceContainer.Namespaces.Select(ParseNamespace).ToDictionary(e => e.Name);
        var scopes = namespaceContainer.Trees.Select(e => ParseTreeMembers(ctx, e)).ToArray();

        Dictionary<string, IMember> members = [];
        for (var i = 0; i < scopes.Length; i++)
        {
            foreach (var (name, member) in scopes[i].Members)
            {
                if (members.TryAdd(name, member)) continue;

                // Reported like any other error (with its place), not thrown: the rest of the files are still read.
                namespaceContainer.Trees[i].Diagnostics.ReportError(
                    DuplicatedNamespaceMemberError(namespaceContainer.Name, name, members[name], member, scopes[i].FilePath));
            }
        }
        members.TrimExcess();
        
        return new TqNamespace(namespaceContainer.Name)
        {
            Namespaces = namespaces.ToImmutableDictionary(),
            Members = members.ToImmutableDictionary(),
            FileScopes =  [.. scopes],
        };
    }

    private static TqFileScope ParseTreeMembers(STContext ctx, SyntaxTree tree)
    {
        ctx.SrcFile = tree.FilePath;
        ctx.Diagnostics = tree.Diagnostics;
        
        var (imports, members) = ParseMemberRoot(ctx, tree.Root);
        var fileScope = new TqFileScope(tree.FilePath)
        {
            Imports = imports,
            Members = members,
        };
        ctx.SrcFile = null!;
        
        return fileScope;
    }

    private enum MemberScope { Root, Struct, Typedef }

    private sealed class LoweredMembers
    {
        public List<TqImportMember> Imports = [];
        public Dictionary<string, IMember> Members = [];
        public List<TqConstructor> Constructors = [];
        public TqDestructor? Destructor;
        public List<TqNumericCase> NumericCases = [];
    }

    private static (TqImportMember[], Dictionary<string, IMember>) ParseMemberRoot(STContext ctx, SyntaxNode[] root)
    {
        var lowered = LowerMembers(ctx, root, MemberScope.Root);
        return ([..lowered.Imports], lowered.Members);
    }

    /// <summary>
    /// Lowers what a file, a struct or a typedef holds. Each kind of container accepts some declarations only;
    /// an error in one member is reported and the next one is still lowered.
    /// </summary>
    private static LoweredMembers LowerMembers(STContext ctx, IEnumerable<SyntaxNode> nodes, MemberScope scope)
    {
        var result = new LoweredMembers();
        var members = result.Members;
        List<AttributeNode> attributes = [];

        foreach (var node in nodes)
        {
            try
            {
                if (node is AttributeNode attributeNode)
                {
                    attributes.Add(attributeNode);
                    continue;
                }

                if (!Accepts(scope, node))
                    throw Error($"A {Describe(node)} cannot be declared {Where(scope)}", node.GetLoc(ctx.SrcFile));

                switch (node)
                {
                    case ImportDirectiveNode importNode:
                    {
                        var import = LowerImportMember(ctx, importNode);
                        if (attributes.Count > 0)
                            throw Error("Attributes cannot be applied to import directive", importNode.GetLoc(ctx.SrcFile));
                        result.Imports.Add(import);
                    }
                    break;

                    case FieldDeclarationNode fieldNode:
                    {
                        var field = LowerFieldMember(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Field), fieldNode);
                        if (!members.TryAdd(field.Name, field)) throw DuplicatedNameError(field.Name, fieldNode.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    case PropertyDeclarationNode propertyNode:
                    {
                        var property = LowerPropertyMember(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Field), propertyNode);
                        if (!members.TryAdd(property.Name, property)) throw DuplicatedNameError(property.Name, propertyNode.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    case FunctionDeclarationNode functionNode:
                    {
                        var function = LowerFunctionMember(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Function), functionNode);
                        AddFunction(members, function, functionNode.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    case ConstructorDeclarationNode constructorNode:
                        result.Constructors.Add(LowerConstructor(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Function), constructorNode));
                    break;

                    case DestructorDeclarationNode destructorNode:
                    {
                        var destructor = LowerDestructor(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Function), destructorNode);
                        if (result.Destructor != null) throw Error("A struct has only one destructor", destructorNode.GetLoc(ctx.SrcFile));
                        result.Destructor = destructor;
                    }
                    break;

                    case StructDeclarationNode structNode:
                    {
                        var structure = LowerStructMember(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Struct), structNode);
                        if (!members.TryAdd(structure.Name, structure)) throw DuplicatedNameError(structure.Name, structNode.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    case TypedefDeclarationNode typedefNode:
                    {
                        var typedef = LowerTypedefMember(ctx, LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Typedef), typedefNode);
                        if (!members.TryAdd(typedef.Name, typedef)) throw DuplicatedNameError(typedef.Name, typedefNode.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    case TypedefNumberedCaseDeclaration numbered:
                    {
                        LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Case);
                        var location = numbered.GetLoc(ctx.SrcFile);
                        result.NumericCases.Add(new TqNumericCase(
                            [..numbered.IntegerLiterals.Select(literal =>
                                (IrComptimeInt)LowerExpression(ctx, literal.value))], location));
                    }
                    break;

                    case TypedefNamedCaseDeclaration named:
                    {
                        var attributesOfCase = LowerAttributes(ctx, attributes.Dump(), AttributeTarget.Case);
                        var value = named is TypedefNamedCaseWithValueDeclaration withValue
                            ? LowerExpression(ctx, withValue.Value)
                            : null;
                        var entry = new TqNamedCase(named.Name.Value, value, named.GetLoc(ctx.SrcFile)) { Attributes = attributesOfCase };
                        if (!members.TryAdd(entry.Name, entry)) throw DuplicatedNameError(entry.Name, named.Name.GetLoc(ctx.SrcFile));
                    }
                    break;

                    default: throw new InvalidOperationException($"Unknown node type: {node.GetType().FullName}");
                }
            }
            catch (CompilationError e)
            {
                attributes.Clear();
                ctx.Diagnostics.ReportError(e);
            }
        }

        if (attributes.Count > 0)
            ctx.Diagnostics.ReportError(Error("Attributes have no declaration to apply to", attributes[0].GetLoc(ctx.SrcFile)));

        members.TrimExcess();
        return result;
    }

    private static bool Accepts(MemberScope scope, SyntaxNode node) => scope switch
    {
        MemberScope.Root => node is ImportDirectiveNode or FieldDeclarationNode or PropertyDeclarationNode
            or FunctionDeclarationNode or StructDeclarationNode or TypedefDeclarationNode,
        MemberScope.Struct => node is FieldDeclarationNode or PropertyDeclarationNode or FunctionDeclarationNode
            or ConstructorDeclarationNode or DestructorDeclarationNode,
        _ => node is FieldDeclarationNode or FunctionDeclarationNode or TypedefCaseDeclaration,
    };

    private static string Describe(SyntaxNode node) => node switch
    {
        ImportDirectiveNode => "import",
        FieldDeclarationNode => "field",
        PropertyDeclarationNode => "property",
        FunctionDeclarationNode => "function",
        ConstructorDeclarationNode => "constructor",
        DestructorDeclarationNode => "destructor",
        StructDeclarationNode { IsProtocol: true } => "protocol",
        StructDeclarationNode => "struct",
        TypedefDeclarationNode => "typedef",
        TypedefCaseDeclaration => "case",
        _ => "declaration",
    };

    private static string Where(MemberScope scope) => scope switch
    {
        MemberScope.Root => "at the top level of a file",
        MemberScope.Struct => "inside a struct",
        _ => "inside a typedef",
    };

    /// <summary>Overloads of the same name are collected in a function group.</summary>
    private static void AddFunction(Dictionary<string, IMember> members, TqFunction function, SourceLocation location)
    {
        if (!members.TryGetValue(function.Name, out var existing))
        {
            members.Add(function.Name, function);
            return;
        }

        switch (existing)
        {
            case TqFunction first:
                var group = new TqFunctionGroup(function.Name);
                group.Functions.Add(first);
                group.Functions.Add(function);
                members[function.Name] = group;
                break;

            case TqFunctionGroup functionGroup:
                functionGroup.Functions.Add(function);
                break;

            default: throw DuplicatedNameError(function.Name, location);
        }
    }

    /// <summary>An attribute with a wrong argument is reported and dropped; the member itself is still lowered.</summary>
    private static TqAttribute[] LowerAttributes(STContext ctx, AttributeNode[] attributeNodes, AttributeTarget target)
    {
        List<TqAttribute> attributes = [];

        foreach (var node in attributeNodes)
        {
            var location = node.GetLoc(ctx.SrcFile);
            IrExpression[] arguments;
            try { arguments = node.Arguments != null ? LowerArgumentsList(ctx, node.Arguments).arguments : []; }
            catch (InvalidOperationException)
            {
                ctx.Diagnostics.ReportError(Error($"Unsupported argument in attribute '@{node.Identifier.Value}'", location));
                continue;
            }

            var (attribute, error) = BuiltinAttributes.Create(node.Identifier.Value, arguments, location);
            if (attribute == null) ctx.Diagnostics.ReportError(Error(error!, location));
            else attributes.Add(attribute);
        }

        foreach (var (message, location) in BuiltinAttributes.Check(attributes, target))
            ctx.Diagnostics.ReportError(Error(message, location));

        return [.. attributes];
    }
    
    private static TqImportMember LowerImportMember(STContext ctx, ImportDirectiveNode importNode)
    {
        var baseNamespace = importNode.NamespaceIdentifier.Value;
        Dictionary<string, (SourceLocation, string)>? importMap = null;

        if (importNode.ImportMembers != null)
        {
            importMap = [];
            foreach (var (i, _) in importNode.ImportMembers.Identifiers)
            {
                switch (i)
                {
                    case MembersCollectionPureItemNode pureItem:
                    {
                        var name = pureItem.value.Value;
                        importMap.Add(name, (pureItem.GetLoc(ctx.SrcFile), name));
                    } break;
                    
                    case MembersCollectionAliasedItemNode aliasedItem:
                    {
                        var alias = aliasedItem.alias.Value;
                        var name = aliasedItem.value.Value;
                        importMap.Add(alias, (aliasedItem.GetLoc(ctx.SrcFile), name));
                    } break;
                    
                    default: throw new NotImplementedException();
                }
            }
        }
        
        return new TqImportMember(importNode.GetLoc(ctx.SrcFile), baseNamespace, importMap);
    }
    private static TqField LowerFieldMember(STContext ctx, TqAttribute[] attributes, FieldDeclarationNode fieldNode)
    {
        var type = fieldNode.Type != null ? LowerExpression(ctx, fieldNode.Type) : null;
        var name = fieldNode.Name.Value;
        var value = fieldNode.Value != null ? LowerExpression(ctx, fieldNode.Value) : null;

        // `const T x` is `let Const(T) x`
        if (fieldNode.IsConst) type = CompilerStd.Types.ConstOf(fieldNode.GetLoc(ctx.SrcFile), type);

        return new TqField(type, name, value, fieldNode.GetLoc(ctx.SrcFile)) { Attributes = attributes };
    }
    /// <summary>
    /// The accessors become functions of the struct (`get_name`, `set_name`) that the property holds. One that has
    /// no body and no function is automatic: the backend gives the property its storage.
    /// </summary>
    private static TqProperty LowerPropertyMember(STContext ctx, TqAttribute[] attributes, PropertyDeclarationNode node)
    {
        var name = node.Name.Value;
        var location = node.GetLoc(ctx.SrcFile);
        var type = node.Type != null ? LowerExpression(ctx, node.Type) : null;
        var property = new TqProperty(type, name, location) { Attributes = attributes };

        if (node.Accessors.Length == 0)
            throw Error($"The property '{name}' needs a 'get' or a 'set'", location);

        foreach (var accessor in node.Accessors)
        {
            var isGetter = accessor.IsGetter;
            var accessorLocation = accessor.GetLoc(ctx.SrcFile);

            if (isGetter ? property.HasGetter : property.HasSetter)
                throw Error($"The property '{name}' has more than one '{accessor.Keyword.Value}'", accessorLocation);

            // `let name => value` / `let T name => { ... }`: a getter that is written right here.
            if (accessor.IsArrow)
            {
                if (!isGetter)
                    throw Error($"The property '{name}' cannot write '{accessor.Keyword.Value} =>': only a getter can use it", accessorLocation);

                if (type == null && accessor.Body != null)
                    throw Error($"The property '{name}' needs a type: only '=> value' can give it", location);

                var getter = new TqFunction($"get_{name}", accessorLocation)
                {
                    Parameters = [],
                    ReturnType = type,
                    Attributes = [..attributes.OfType<TqBuiltinAttribute>().Where(attribute => attribute.Kind == BuiltinAttribute.Static)],
                };

                if (accessor.Body != null)
                {
                    getter.Body = LowerScope(ctx, accessor.Body);
                }
                else
                {
                    var value = LowerExpression(ctx, accessor.Function!);
                    getter.Body = new IrBody(accessorLocation);
                    getter.Body.Children.Add(new IrReturnStatement(accessorLocation, value));
                    property.InfersType = type == null;
                }

                property.GetterFunction = getter;
                continue;
            }

            if (accessor.Function != null)
            {
                var source = LowerExpression(ctx, accessor.Function);
                if (isGetter) property.GetterSource = source; else property.SetterSource = source;
                continue;
            }

            if (type == null)
                throw Error($"The property '{name}' needs a type: only accessors defined by a function can give it", location);

            var function = new TqFunction(isGetter ? $"get_{name}" : $"set_{name}", accessorLocation)
            {
                Parameters = isGetter ? [] : [new TqParameter(type, "value")],
                ReturnType = isGetter ? type : null,
                // `@static` on the property makes its accessors static.
                Attributes = [..attributes.OfType<TqBuiltinAttribute>().Where(attribute => attribute.Kind == BuiltinAttribute.Static)],
            };

            if (accessor.Body != null) function.Body = LowerScope(ctx, accessor.Body);

            if (isGetter) property.GetterFunction = function; else property.SetterFunction = function;
        }

        property.Getter = property.GetterFunction;
        property.Setter = property.SetterFunction;
        return property;
    }

    private static TqFunction LowerFunctionMember(STContext ctx, TqAttribute[] attributes, FunctionDeclarationNode functionNode)
    {
        var name = functionNode.Name.Value;
        var type = functionNode.ReturnType != null ? LowerExpression(ctx, functionNode.ReturnType) : null;
        // TODO body
        
        var function = new TqFunction(name, functionNode.GetLoc(ctx.SrcFile))
        {
            Parameters = LowerParameters(ctx, functionNode.Parameters),
            ReturnType = type,
            Attributes = attributes,
        };

        // A conversion takes one value and gives another.
        foreach (var attribute in attributes.OfType<TqBuiltinAttribute>()
                     .Where(attribute => attribute.Kind is BuiltinAttribute.ImplicitConvert or BuiltinAttribute.ExplicitConvert))
        {
            if (function.Parameters.Length != 1 || function.ReturnType == null)
                ctx.Diagnostics.ReportError(Error(
                    $"'@{attribute.Name}' needs a function with exactly one parameter and a return type", attribute.Location));
        }

        // `@onset` takes the value that is being assigned.
        foreach (var attribute in attributes.OfType<TqBuiltinAttribute>().Where(attribute => attribute.Kind == BuiltinAttribute.OnSet))
        {
            if (function.Parameters.Length != 1)
                ctx.Diagnostics.ReportError(Error("'@onset' needs a function with exactly one parameter", attribute.Location));
        }
        if (functionNode.Body != null) function.Body = LowerScope(ctx, functionNode.Body);
        else if (functionNode.Expression != null)
        {
            // `=> value` returns the value; in a function with no return type it is run and nothing is returned.
            var value = LowerExpression(ctx, functionNode.Expression);
            var location = functionNode.Expression.GetLoc(ctx.SrcFile);
            function.Body = new IrBody(location);
            function.Body.Children.Add(type != null ? new IrReturnStatement(location, value) : new IrExpressionStatement(location, value));
        }
        return function;
    }
    private static TqConstructor LowerConstructor(STContext ctx, TqAttribute[] attributes, ConstructorDeclarationNode node)
    {
        var constructor = new TqConstructor(node.GetLoc(ctx.SrcFile))
        {
            Parameters = LowerParameters(ctx, node.Parameters),
            ReturnType = node.ReturnType != null ? LowerExpression(ctx, node.ReturnType) : null,
            Attributes = attributes,
        };
        if (node.Body != null) constructor.Body = LowerScope(ctx, node.Body);
        return constructor;
    }

    private static TqDestructor LowerDestructor(STContext ctx, TqAttribute[] attributes, DestructorDeclarationNode node)
    {
        var destructor = new TqDestructor(node.GetLoc(ctx.SrcFile))
        {
            Parameters = LowerParameters(ctx, node.Parameters),
            ReturnType = node.ReturnType != null ? LowerExpression(ctx, node.ReturnType) : null,
            Attributes = attributes,
        };
        if (node.Body != null) destructor.Body = LowerScope(ctx, node.Body);
        return destructor;
    }

    private static TqStruct LowerStructMember(STContext ctx, TqAttribute[] attributes, StructDeclarationNode structNode)
    {
        // A `protocol` is a struct with no fields and no code of its own: it is the interface (`Interface`) of the struct it is.
        if (structNode.IsProtocol)
        {
            foreach (var attribute in attributes.OfType<TqBuiltinAttribute>()
                         .Where(attribute => attribute.Kind is BuiltinAttribute.Final or BuiltinAttribute.Abstract or BuiltinAttribute.RefOnly
                             or BuiltinAttribute.ValueOnly or BuiltinAttribute.Packed or BuiltinAttribute.Union))
                ctx.Diagnostics.ReportError(Error($"Attribute '@{attribute.Name}' cannot be applied to the protocol '{structNode.Name.Value}'", attribute.Location));

            attributes = [.. attributes, new TqBuiltinAttribute(BuiltinAttribute.Interface, "protocol", [], structNode.GetLoc(ctx.SrcFile))];
        }

        var lowered = LowerMembers(ctx, structNode.Body.Children, MemberScope.Struct);
        AddGeneratedClone(ctx, structNode, attributes, lowered);

        var structure = new TqStruct(structNode.Name.Value, structNode.GetLoc(ctx.SrcFile))
        {
            Parameters = structNode.Parameters != null ? LowerParameters(ctx, structNode.Parameters) : [],
            Attributes = attributes,
            Extends = structNode.extends != null ? LowerExpression(ctx, structNode.extends.Value.type) : null,
            Implements = structNode.Implements != null
                ? [..structNode.Implements.Protocols.Select(protocol => LowerExpression(ctx, protocol.node))]
                : [],
            Members = lowered.Members.ToImmutableDictionary(),
            Constructors = lowered.Constructors,
            Destructor = lowered.Destructor,
        };

        // A function knows the type it belongs to: whether it is abstract depends on it.
        SetOwner(structure, structure.Members.Values);
        foreach (var constructor in structure.Constructors) constructor.Owner = structure;
        if (structure.Destructor != null) structure.Destructor.Owner = structure;

        return structure;
    }

    /// <summary>
    /// A struct by value that implements `Cloneable` and does not write its `clone` gets the one that copies it as it is: `func clone() self => this`.
    /// What the struct writes is used instead (a deep copy of what it points to, say). A struct that has a destructor cannot implement `Cloneable`,
    /// which the inheritance checker reports.
    /// </summary>
    private static void AddGeneratedClone(STContext ctx, StructDeclarationNode structNode, TqAttribute[] attributes, LoweredMembers lowered)
    {
        if (structNode.IsProtocol || structNode.Implements == null || lowered.Members.ContainsKey("clone")) return;
        if (attributes.OfType<TqBuiltinAttribute>().Any(attribute => attribute.Kind == BuiltinAttribute.RefOnly)) return;

        // The protocol is only a name here: the binder has not resolved it.
        static string? LastName(IrExpression expression) => expression switch
        {
            IrReference { Reference: UnsolvedRef unsolved } => unsolved.Value,
            IrAccess { access: IrReference { Reference: UnsolvedRef unsolved } } => unsolved.Value,
            _ => null,
        };

        if (!structNode.Implements.Protocols.Any(protocol => LastName(LowerExpression(ctx, protocol.node)) == "Cloneable")) return;

        var location = structNode.GetLoc(ctx.SrcFile);
        var clone = new TqFunction("clone", location)
        {
            Parameters = [],
            ReturnType = new IrReference(location, new UnsolvedRef("self")),
            Attributes = [new TqBuiltinAttribute(BuiltinAttribute.Override, "override", [], location)],
            Body = new IrBody(location),
        };
        clone.Body.Children.Add(new IrReturnStatement(location, new IrReference(location, new UnsolvedRef("this"))));
        lowered.Members["clone"] = clone;
    }

    private static void SetOwner(IObjectType owner, IEnumerable<IMember> members)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case TqFunctionGroup group:
                    foreach (var overload in group) overload.Owner = owner;
                    break;

                case TqFunction function:
                    function.Owner = owner;
                    break;

                case TqProperty property:
                    property.Owner = owner;
                    if (property.GetterFunction != null) property.GetterFunction.Owner = owner;
                    if (property.SetterFunction != null) property.SetterFunction.Owner = owner;
                    break;
            }
        }
    }

    private static TqTypedef LowerTypedefMember(STContext ctx, TqAttribute[] attributes, TypedefDeclarationNode typedefNode)
    {
        var lowered = LowerMembers(ctx, typedefNode.Body.Children, MemberScope.Typedef);

        var typedef = new TqTypedef(typedefNode.Name.Value, typedefNode.GetLoc(ctx.SrcFile))
        {
            Attributes = attributes,
            UnderlyingType = typedefNode.UnderlyingType != null ? LowerExpression(ctx, typedefNode.UnderlyingType.Value.Type) : null,
            Members = lowered.Members.ToImmutableDictionary(),
            NumericCases = [..lowered.NumericCases],
        };

        foreach (var entry in lowered.Members.Values.OfType<TqNamedCase>()) entry.Typedef = typedef;
        SetOwner(typedef, typedef.Members.Values);
        return typedef;
    }

    private static TqParameter[] LowerParameters(STContext ctx, ParametersCollectionNode nodes) =>
        [.. nodes.Select(node =>
        {
            if (node.Attribute is { } attribute && attribute.Identifier.Value != "consume")
                throw Error($"The attribute '@{attribute.Identifier.Value}' does not exist for a parameter; the one there is is '@consume'", attribute.GetLoc(ctx.SrcFile));

            return new TqParameter(LowerExpression(ctx, node.Type), node.Name.Value) { Consume = node.Attribute != null };
        })];

    private static IrBody LowerScope(STContext ctx, ScopeNode scope)
    {
        var body = new IrBody(scope.GetLoc(ctx.SrcFile)) { EndLocation = scope.RightBrace.GetLoc(ctx.SrcFile) };
        body.Children.AddRange(LowerStatements(ctx, scope.Children));
        return body;
    }
    
    private static IEnumerable<IrStatement> LowerStatements(STContext ctx, IEnumerable<StatementNode> statements)
    {
        var nodes = statements.ToList();

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];

            switch (node)
            {
                case IfStatementNode ifNode:
                {
                    // The `elif` and `else` that follow belong to this `if`.
                    List<(SourceLocation Location, IrExpression Condition, IrStatement Body)> branches =
                        [(ifNode.GetLoc(ctx.SrcFile), LowerExpression(ctx, ifNode.Condition), LowerStatement(ctx, ifNode.Statement))];
                    IrStatement? otherwise = null;

                    while (i + 1 < nodes.Count)
                    {
                        if (nodes[i + 1] is ElifStatementNode elif)
                        {
                            branches.Add((elif.GetLoc(ctx.SrcFile), LowerExpression(ctx, elif.Condition), LowerStatement(ctx, elif.Statement)));
                            i++;
                        }
                        else if (nodes[i + 1] is ElseStatementNode elseNode)
                        {
                            otherwise = LowerStatement(ctx, elseNode.Statement);
                            i++;
                            break;
                        }
                        else break;
                    }

                    var chain = otherwise;
                    for (var b = branches.Count - 1; b >= 0; b--)
                        chain = new IrIf(branches[b].Location, branches[b].Condition, branches[b].Body, chain);

                    yield return chain!;
                }
                break;

                case ElifStatementNode:
                    throw Error("'elif' without a preceding 'if'", node.GetLoc(ctx.SrcFile));

                case ElseStatementNode:
                    throw Error("'else' without a preceding 'if'", node.GetLoc(ctx.SrcFile));

                case ScopeNode scope:
                    yield return LowerScope(ctx, scope);
                break;

                case WhileStatementNode whileNode:
                {
                    // The declaration has to say `let`: `while i = 0 : ...` does not declare anything.
                    var declaration = whileNode.Declaration != null ? LowerExpression(ctx, whileNode.Declaration) : null;
                    if (declaration is not (IrLocal or IrAssign { Target: IrLocal }) && declaration != null)
                        throw Error("The declaration of 'while' must declare a variable with 'let'", declaration.Location);

                    yield return new IrWhile(
                        whileNode.GetLoc(ctx.SrcFile),
                        declaration,
                        LowerExpression(ctx, whileNode.Condition),
                        whileNode.Step != null ? LowerExpression(ctx, whileNode.Step) : null,
                        LowerStatement(ctx, whileNode.Statement)
                    );
                }
                break;

                case ForStatementNode forNode:
                {
                    IrLocal Variable(IdentifierExpressionNode name) =>
                        new(name.GetLoc(ctx.SrcFile), null, name.Value) { IsReadOnly = true };

                    yield return new IrFor(
                        forNode.GetLoc(ctx.SrcFile),
                        LowerExpression(ctx, forNode.Collection),
                        Variable(forNode.Item),
                        forNode.Index != null ? Variable(forNode.Index) : null,
                        LowerStatement(ctx, forNode.Statement)
                    );
                }
                break;

                case ThrowStatementNode throwStatement:
                    yield return new IrReturnStatement(node.GetLoc(ctx.SrcFile), LowerExpression(ctx, throwStatement.Value), Throws: true);
                    break;

                case BreakStatementNode breakStatement:
                    yield return new IrBreak(node.GetLoc(ctx.SrcFile),
                        Value: breakStatement.Value != null ? LowerExpression(ctx, breakStatement.Value) : null);
                break;

                case ContinueStatementNode:
                    yield return new IrContinue(node.GetLoc(ctx.SrcFile));
                break;

                case DeferStatementNode deferStatement:
                    yield return new IrDefer(
                        deferStatement.GetLoc(ctx.SrcFile),
                        LowerStatement(ctx, deferStatement.Statement),
                        deferStatement.IsErrorOnly,
                        deferStatement.Error != null ? new IrLocal(deferStatement.Error.GetLoc(ctx.SrcFile), null, deferStatement.Error.Value) : null);
                break;

                case DeleteStatementNode deleteStatement:
                    yield return new IrDelete(deleteStatement.GetLoc(ctx.SrcFile), LowerExpression(ctx, deleteStatement.Expression));
                break;

                case ReturnStatementNode returnStatement:
                    yield return new IrReturnStatement(
                        returnStatement.GetLoc(ctx.SrcFile),
                        returnStatement.Expression != null ? LowerExpression(ctx, returnStatement.Expression) : null
                    );
                break;

                case ExpressionStatementNode exprNode:
                    yield return new IrExpressionStatement(node.GetLoc(ctx.SrcFile), LowerExpression(ctx, exprNode.Expression));
                break;

                default: throw new InvalidOperationException($"Unknown node type: {node.GetType().FullName}");
            }
        }
    }

    /// <summary>The branch of an `if`: a scope, or a single statement.</summary>
    private static IrStatement LowerStatement(STContext ctx, StatementNode node)
    {
        var lowered = LowerStatements(ctx, [node]).ToList();
        if (lowered.Count == 1) return lowered[0];

        var body = new IrBody(node.GetLoc(ctx.SrcFile));
        body.Children.AddRange(lowered);
        return body;
    }

    private static IrExpression LowerExpression(STContext ctx, ExpressionNode node)
    {
        switch (node)
        {
            case CompoundIdentifierExpressionNode compoundIdentifier:
            {
                var identifiers = compoundIdentifier.Identifier;
                if (identifiers.IsEmpty) throw new InvalidOperationException("Compound identifier cannot be empty.");

                var identifiers_0 = identifiers[0].token;
                IrExpression result = new IrReference(identifiers_0.GetLoc(ctx.SrcFile), new UnsolvedRef(identifiers_0.Value));

                for (var i = 1; i < identifiers.Length; i++)
                {
                    var token = identifiers[i].token;
                    result = new IrAccess(
                        compoundIdentifier.GetLoc(ctx.SrcFile), result,
                        new IrReference(token.GetLoc(ctx.SrcFile), new UnsolvedRef(token.Value)));
                }

                return result;
            }
            
            case IdentifierExpressionNode { Value: "true" or "false" } boolean:
                return new IrComptimeBool(boolean.GetLoc(ctx.SrcFile), boolean.Value == "true");

            case IdentifierExpressionNode { Value: "null" } nothing:
                return new IrNull(nothing.GetLoc(ctx.SrcFile));

            case IdentifierExpressionNode identifier:
                return new IrReference(
                    identifier.GetLoc(ctx.SrcFile),
                    new UnsolvedRef(identifier.Value)
                );

            case StringExpressionNode stringExp:
            {
                var parts = new List<IrExpression>();
                var formats = new List<IrFormatStage[]?>();
                var literal = new StringBuilder();

                // The strings of the lines that follow are one string with a line feed between each two.
                var lines = new List<StringContentNode?>();
                lines.AddRange(stringExp.Contents);
                foreach (var following in stringExp.Following)
                {
                    lines.Add(null);
                    lines.AddRange(following.Contents);
                }

                foreach (var content in lines)
                {
                    switch (content)
                    {
                        case null:
                            literal.Append('\n');
                        break;

                        case StringCharacterLiteralNode character:
                            literal.Append(character.GetCharacterLiteralValue());
                        break;

                        case StringLiteralNode text:
                            literal.Append(text.Value.Value);
                        break;

                        // `"a \{x} b"`: the text before it, then the expression.
                        case InterpolatedExpressionNode interpolation:
                        {
                            if (literal.Length > 0)
                            {
                                parts.Add(new IrStringConstant(stringExp.GetLoc(ctx.SrcFile), literal.ToString()));
                                formats.Add(null);
                                literal.Clear();
                            }

                            parts.Add(LowerExpression(ctx, interpolation.Expressison));
                            formats.Add(interpolation.Stages.Length == 0 ? null : [.. interpolation.Stages.Select(stage => LowerFormatStage(ctx, stage))]);
                        }
                        break;

                        default:
                            throw new NotSupportedException($"Unsupported string content: {content.GetType().Name}");
                    }
                }

                if (literal.Length > 0)
                {
                    parts.Add(new IrStringConstant(stringExp.GetLoc(ctx.SrcFile), literal.ToString()));
                    formats.Add(null);
                }
                
                return parts.Count switch
                {
                    0 => new IrStringConstant(stringExp.GetLoc(ctx.SrcFile), string.Empty),
                    1 when parts[0] is IrStringConstant constant => constant,
                    _ => new IrStringConcat(stringExp.GetLoc(ctx.SrcFile), parts.ToArray()) { Formats = formats.Any(format => format != null) ? [.. formats] : null },
                };
            }

            case CharacterExpressionNode character:
                return new IrCharConstant(character.GetLoc(ctx.SrcFile), character.CodePoint);

            case ArrayLiteralExpressionNode array:
                return new IrArray(array.GetLoc(ctx.SrcFile), [..array.Select(element => LowerExpression(ctx, element))]);

            case IntegerLiteralExpressionNode integer:
                return new IrComptimeInt(integer.GetLoc(ctx.SrcFile), integer.Value);

            case SliceTypeModifierNode sliceTypeModifier:
                return new IrSliceTypeModifier(
                    sliceTypeModifier.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, sliceTypeModifier.ElementType)
                );

            // `[5]T`: the size is a constant (a literal, a `const` or an operation on them), which the binder gives its value.
            case ArrayTypeModifierNode arrayType:
                return new IrArrayTypeModifier(
                    arrayType.GetLoc(ctx.SrcFile), LowerExpression(ctx, arrayType.Length), LowerExpression(ctx, arrayType.ElementType));

            case MatchExpressionNode match:
                return new IrMatch(
                    match.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, match.Subject),
                    [..match.Arms.Select(arm => new IrMatchArm(
                        arm.GetLoc(ctx.SrcFile),
                        [..arm.Patterns.Select(pattern => LowerExpression(ctx, pattern.node))],
                        arm.Body is ScopeNode scope ? LowerScope(ctx, scope) : LowerExpression(ctx, (ExpressionNode)arm.Body),
                        Binding: arm.Binding != null ? new IrLocal(arm.Binding.GetLoc(ctx.SrcFile), null, arm.Binding.Value) : null))])
                {
                    EndLocation = match.RightBrace.GetLoc(ctx.SrcFile),
                };

            case RangeExpressionNode range:
                return new IrRange(
                    range.GetLoc(ctx.SrcFile),
                    range.From != null ? LowerExpression(ctx, range.From) : null,
                    range.To != null ? LowerExpression(ctx, range.To) : null,
                    range.Step != null ? LowerExpression(ctx, range.Step) : null);

            case AddressOfExpressionNode addressOf:
                return new IrAddressOf(addressOf.GetLoc(ctx.SrcFile), LowerExpression(ctx, addressOf.Operand));

            case MemberAccessExpressionNode access:
                return new IrAccess(
                    access.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, access.Left),
                    new IrReference(
                        access.Right.GetLoc(ctx.SrcFile),
                        new UnsolvedRef(access.Right.Value)
                    )
                );
            
            case AssignmentExpressionNode assignment:
            {
                var location = assignment.GetLoc(ctx.SrcFile);
                var target = LowerExpression(ctx, assignment.Left);

                // `let T x = ∅`: the declaration, with no value.
                if (assignment.Right is IdentifierExpressionNode { Value: "∅" } && assignment.Op.Kind == TokenKind.Equals && target is IrLocal undefined)
                    return undefined with { IsUndefined = true };

                var source = LowerExpression(ctx, assignment.Right);

                // `a += b` is `a = a + b`; the target is evaluated twice.
                if (CompoundOperator(assignment.Op.Kind) is { } compound)
                    source = new IrBinary(location, compound, target, source);

                return new IrAssign(location, target, source);
            }

            case LogicalExpressionNode logical:
                return new IrLogical(
                    logical.GetLoc(ctx.SrcFile),
                    logical.Op.Value == "and",
                    LowerExpression(ctx, logical.Left),
                    LowerExpression(ctx, logical.Right));

            case IsExpressionNode isExpression:
            {
                var location = isExpression.GetLoc(ctx.SrcFile);
                var test = new IrTypeTest(
                    location,
                    LowerExpression(ctx, isExpression.Value),
                    LowerExpression(ctx, isExpression.Type),
                    SameType: false,
                    Binding: isExpression.Binding is { } binding
                        ? new IrLocal(binding.GetLoc(ctx.SrcFile), null, binding.Value)
                        : null);

                // `is not` is the test, negated.
                return isExpression.Not != null ? new IrUnary(location, UnaryOperator.Not, test) : test;
            }

            case TernaryExpressionNode ternary:
                return new IrConditional(
                    ternary.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, ternary.Condition),
                    LowerExpression(ctx, ternary.Then),
                    LowerExpression(ctx, ternary.Else));

            case BinaryExpressionNode binary:
                return new IrBinary(
                    binary.GetLoc(ctx.SrcFile),
                    BinaryOperatorOf(binary.Op.Kind),
                    LowerExpression(ctx, binary.Left),
                    LowerExpression(ctx, binary.Right));

            case UnaryPrefixExpressionNode prefix:
            {
                var operand = LowerExpression(ctx, prefix.Exp);
                var location = prefix.GetLoc(ctx.SrcFile);

                if (prefix.Op.Value == "try") return new IrUnary(location, UnaryOperator.Try, operand);

                // A negative literal is one literal, so that it can still take the type of what it is used with.
                if (prefix.Op.Kind == TokenKind.Minus)
                {
                    if (operand is IrComptimeInt integer) return integer with { Location = location, BigInteger = -integer.BigInteger };
                    if (operand is IrComptimeDecimal number) return number with { Location = location, Value = -number.Value };
                }

                return new IrUnary(location, UnaryOperatorOf(prefix.Op.Kind), operand);
            }

            // `x catch value` is `x catch { break value }`.
            case CatchExpressionNode { Fallback: { } fallback } caught:
            {
                var given = LowerExpression(ctx, fallback);
                var body = new IrBody(caught.GetLoc(ctx.SrcFile));
                body.Children.Add(new IrBreak(fallback.GetLoc(ctx.SrcFile), null, given));
                return new IrCatch(caught.GetLoc(ctx.SrcFile), LowerExpression(ctx, caught.Exp), null, body);
            }

            case CatchExpressionNode caught:
                return new IrCatch(
                    caught.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, caught.Exp),
                    caught.Error != null ? new IrLocal(caught.Error.GetLoc(ctx.SrcFile), null, caught.Error.Value) : null,
                    LowerScope(ctx, caught.Body!));

            case UnaryPostfixExpressionNode postfix:
                return new IrUnary(
                    postfix.GetLoc(ctx.SrcFile),
                    postfix.Op.Kind == TokenKind.Bang ? UnaryOperator.Ignored : UnaryOperatorOf(postfix.Op.Kind),
                    LowerExpression(ctx, postfix.Exp),
                    IsPostfix: true);

            case IndexExpressionNode index:
                return new IrIndex(
                    index.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, index.Callee),
                    [..index.Indices.Arguments.Select(element => LowerExpression(ctx, element.node))]);

            case ParenthesisExpressionNode parenthesis:
                return LowerExpression(ctx, parenthesis.Expression);

            // `*T` is `Ref(T)`. (`!T` and `?T` are unary operators until the binder knows that the operand is a type.)
            case ReferenceTypeModifierNode reference:
                return CompilerStd.Types.Apply(CompilerStd.Types.Ref, reference.GetLoc(ctx.SrcFile), LowerExpression(ctx, reference.ValueType));

            case DecimalLiteralExpressionNode number:
                return new IrComptimeDecimal(number.GetLoc(ctx.SrcFile), number.Value);
            
            case CallExpressionNode call:
                return new IrCall(
                    call.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, call.Callee),
                    LowerArgumentsList(ctx, call.Arguments)
                );
            
            case NewExpressionNode newExpr:
                return new IrNew(
                    newExpr.GetLoc(ctx.SrcFile),
                    newExpr.Type != null ? LowerExpression(ctx, newExpr.Type) : null,
                    LowerArgumentsList(ctx, newExpr.Arguments)
                );
            
            case ConversionExpressionNode conversion:
                return new IrConvert(
                    conversion.GetLoc(ctx.SrcFile),
                    LowerExpression(ctx, conversion.Expression),
                    LowerExpression(ctx, conversion.Type)
                );
            
            case LocalExpressionNode local:
            {
                var localType = local.Type == null ? null : LowerExpression(ctx, local.Type);
                if (local.IsConst) localType = CompilerStd.Types.ConstOf(local.GetLoc(ctx.SrcFile), localType);

                return new IrLocal(local.GetLoc(ctx.SrcFile), localType, local.Name.Value);
            }
            
            default:
                throw new InvalidOperationException($"Unknown node type: {node.GetType().FullName}");
        }
    }
    private static BinaryOperator BinaryOperatorOf(TokenKind kind) => kind switch
    {
        TokenKind.Plus => BinaryOperator.Add,
        TokenKind.AddWrap => BinaryOperator.AddWrap,
        TokenKind.AddOnBounds => BinaryOperator.AddOnBounds,
        TokenKind.Minus => BinaryOperator.Sub,
        TokenKind.SubWrap => BinaryOperator.SubWrap,
        TokenKind.SubOnBounds => BinaryOperator.SubOnBounds,
        TokenKind.Star => BinaryOperator.Mul,
        TokenKind.MulWrap => BinaryOperator.MulWrap,
        TokenKind.MulOnBounds => BinaryOperator.MulOnBounds,
        TokenKind.Slash => BinaryOperator.Div,
        TokenKind.DivFloor => BinaryOperator.DivFloor,
        TokenKind.DivCeil => BinaryOperator.DivCeil,
        TokenKind.Rest => BinaryOperator.Rest,
        TokenKind.Coalesce => BinaryOperator.Coalesce,
        TokenKind.BitwiseAnd => BinaryOperator.BitAnd,
        TokenKind.BitwiseOr => BinaryOperator.BitOr,
        TokenKind.BitwiseXor => BinaryOperator.BitXor,
        TokenKind.BitShiftLeft => BinaryOperator.ShiftLeft,
        TokenKind.BitShiftRight => BinaryOperator.ShiftRight,
        TokenKind.BitShiftLeftWrap => BinaryOperator.ShiftLeftWrap,
        TokenKind.BitShiftRightWrap => BinaryOperator.ShiftRightWrap,
        TokenKind.Power => BinaryOperator.Pow,
        TokenKind.PowerWrap => BinaryOperator.PowWrap,
        TokenKind.PowerOnBounds => BinaryOperator.PowOnBounds,
        TokenKind.EqualsEquals => BinaryOperator.Equal,
        TokenKind.ExactEquals => BinaryOperator.ExactEqual,
        TokenKind.NotEqualsEquals => BinaryOperator.NotEqual,
        TokenKind.NotExactEquals => BinaryOperator.NotExactEqual,
        TokenKind.LeftAngle => BinaryOperator.Less,
        TokenKind.RightAngle => BinaryOperator.Greater,
        TokenKind.LessEqual => BinaryOperator.LessEqual,
        TokenKind.GreaterEqual => BinaryOperator.GreaterEqual,
        _ => throw new InvalidOperationException($"Not a binary operator: {kind}"),
    };

    private static BinaryOperator? CompoundOperator(TokenKind kind) => kind switch
    {
        TokenKind.AddAssign => BinaryOperator.Add,
        TokenKind.SubAssign => BinaryOperator.Sub,
        TokenKind.MulAssign => BinaryOperator.Mul,
        TokenKind.DivAssign => BinaryOperator.Div,
        TokenKind.RestAssign => BinaryOperator.Rest,
        _ => null,
    };

    private static UnaryOperator UnaryOperatorOf(TokenKind kind) => kind switch
    {
        TokenKind.Bang => UnaryOperator.Not,
        TokenKind.QuestionMark => UnaryOperator.Nullable,
        TokenKind.Minus => UnaryOperator.Negate,
        TokenKind.Increment => UnaryOperator.Increment,
        TokenKind.Decrement => UnaryOperator.Decrement,
        TokenKind.Tilde => UnaryOperator.BitNot,
        TokenKind.DotQuestion => UnaryOperator.Unwrap,
        _ => throw new InvalidOperationException($"Not a unary operator: {kind}"),
    };

    private static IrArgumentsList LowerArgumentsList(STContext ctx, ArgumentsCollectionNode args)
    {
        List<IrExpression> argExpressions = [];
        foreach (var i in args) argExpressions.Add(LowerExpression(ctx, i));
        return new IrArgumentsList(args.GetLoc(ctx.SrcFile), [..argExpressions]);
    }
    
    private static LoweringError Error(string message, SourceLocation loc) => new (message, loc);

    /// <summary>
    /// One stage of `\{x | 0>6x}`: `[[fill]align][+][#][0][width][.precision][presentation]`.
    /// <list type="bullet">
    /// <item>`align`: `&lt;` left, `&gt;` right, `^` center; the `fill` is the character before it (a space by default).</item>
    /// <item>`+`: the sign is always written. `#`: the fancy mode, that the type gives a meaning (`0xff` for a number, one item in each line for an array).</item>
    /// <item>`0` before the width: filled with zeros, to the right.</item>
    /// <item>`width` and `.precision`: whole numbers (the precision is the digits after the point of a float).</item>
    /// <item>What is left is the `presentation`, a text that the type reads: `x`, `X`, `b`, `o` and `?` for a number, what is written between the items for an array.</item>
    /// </list>
    /// One space at each end of the stage is not part of it (`| 4 |`): to have more, there are more.
    /// </summary>
    private static IrFormatStage LowerFormatStage(STContext ctx, FormatStageNode stage)
    {
        var text = stage.Text?.Value ?? string.Empty;
        if (text.StartsWith(' ')) text = text[1..];
        if (text.EndsWith(' ')) text = text[..^1];
        var loc = (stage.Text ?? stage.Pipe).GetLoc(ctx.SrcFile);

        bool fancy = false, sign = false;
        string? presentation = null;
        int alignment = 0, width = 0, fill = 0, precision = -1;

        var runes = text.EnumerateRunes().ToArray();
        var i = 0;
        static int Align(Rune c) => c.Value switch { '<' => 0, '>' => 1, '^' => 2, _ => -1 };
        bool Has() => i < runes.Length;
        bool Digit() => Has() && runes[i].Value is >= '0' and <= '9';
        int Number()
        {
            var start = i;
            long value = 0;
            while (Digit() && value < 1_000_000) value = value * 10 + (runes[i++].Value - '0');
            if (value >= 100_000) throw Error("The number in the format is too big", loc);
            return i == start ? 0 : (int)value;
        }

        var explicitAlignment = true;
        if (runes.Length >= 2 && Align(runes[1]) >= 0) { fill = runes[0].Value; alignment = Align(runes[1]); i = 2; }
        else if (runes.Length >= 1 && Align(runes[0]) >= 0) { alignment = Align(runes[0]); i = 1; }
        else explicitAlignment = false;

        if (Has() && runes[i].Value == '+') { sign = true; i++; }
        if (Has() && runes[i].Value == '#') { fancy = true; i++; }

        // `0` is for the zeros only when a width follows it: `06` is the width 6 filled with zeros.
        if (Has() && runes[i].Value == '0' && i + 1 < runes.Length && runes[i + 1].Value is >= '0' and <= '9')
        {
            i++;
            if (fill == 0) fill = '0';
            if (!explicitAlignment) alignment = 1;
        }
        if (Digit()) width = Number();

        if (Has() && runes[i].Value == '.' && i + 1 < runes.Length && runes[i + 1].Value is >= '0' and <= '9')
        {
            i++;
            precision = Number();
        }

        if (Has()) presentation = string.Concat(runes[i..].Select(rune => rune.ToString()));

        return new IrFormatStage(fancy, presentation, alignment, width, fill, precision, sign);
    }
    /// <summary>
    /// Two files of a namespace declare the same name: says what each one is and where the first is, and points at the second.
    /// </summary>
    private static LoweringError DuplicatedNamespaceMemberError(string namespaceName, string name, IMember first, IMember second, string secondFile)
    {
        var firstLocation = LocationOf(first) ?? new SourceLocation(secondFile, default);
        var secondLocation = LocationOf(second) ?? new SourceLocation(secondFile, default);
        var namespaceText = string.IsNullOrEmpty(namespaceName) ? "the global namespace" : $"the namespace '{namespaceName}'";

        var advice = KindOf(first) == "function" && KindOf(second) == "function"
            ? $"Overloads of a function must be declared in the same file (move one of them, or give '{name}' another name)"
            : "Rename one of them";

        var sb = new StringBuilder();
        sb.Append("The name '").Append(name).Append("' is declared twice in ").Append(namespaceText).AppendLine(":");
        sb.Append("The ").Append(KindOf(second)).Append(" at ").AppendLine(secondLocation.ToString());
        sb.Append("conflicts with ").Append(KindOf(first)).Append(" at ").Append(firstLocation.ToString()).AppendLine(".");
        sb.Append(advice);
        
        return new LoweringError(sb.ToString(), secondLocation);
    }

    private static string KindOf(IMember member) => member switch
    {
        TqFunction or TqFunctionGroup => "function",
        TqStruct { IsInterface: true } => "protocol",
        TqStruct => "struct",
        TqTypedef => "typedef",
        TqProperty => "property",
        TqField => "field",
        _ => "member",
    };

    private static SourceLocation? LocationOf(IMember member) => member switch
    {
        TqFunction function => function.SourceLocation,
        TqFunctionGroup { Functions: [var function, ..] } => function.SourceLocation,
        TqStruct structure => structure.SourceLocation,
        TqTypedef typedef => typedef.SourceLocation,
        TqProperty property => property.SourceLocation,
        TqField field => field.SourceLocation,
        _ => null,
    };

    private static LoweringError DuplicatedNameError(string name, SourceLocation loc) => new ($"Member with name '{name}' already previously defined", loc);
    
    private class STContext
    {
        public string SrcFile = null!;
        public DiagnosticBag Diagnostics = null!;
    }
    
    private class LoweringError(string message, SourceLocation location) : CompilationError(message, location);
}
