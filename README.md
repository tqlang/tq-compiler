# tq-compiler


Compilador da linguagem **Tq**, escrito em C# (.NET 10). O alvo atual é gerar código .NET.

O projeto é um único `Tqc.csproj` (assembly `tqc`). Os namespaces continuam `Tqc.*`.

## Estrutura

```
Tqc.csproj            projeto único (Mono.Cecil, Tomlyn)
Src/                  código C# do compilador, uma pasta por etapa
  Core/               SourceSpan, SourceLocation
  Diagnostics/        DiagnosticBag, Guard, erros de compilação
  Syntax/             Lexer, Parser e a AST (Nodes/)
  IR/                 representação intermediária: membros do programa, nós, referências
  Semantics/          AST -> IR (TreeLower) e resolução de nomes (ReferenceBinder)
  Build/              modelo do build.toml (Model/) e leitor TOML (Toml/)
  Dotnet/             lê assemblies .NET com Cecil e expõe como módulo Tq
  Cli/                Program (comando `tqc`), BuildPlanner, árvore de arquivos-fonte
Tq/                   código escrito em Tq
  build.toml          manifesto: módulos e dependências
  Bootstrap/          compilador reescrito em Tq (início)
  Lib/Std             stdlib mínima, a que o compilador atual consegue usar
  Lib/Std-complete    stdlib completa (em grande parte ainda comentada)
  Tests/              testes escritos em Tq
  ilverify.sh         valida o IL gerado
```

## Fluxo de um build

`tqc build_toml [build.toml]`, em `Cli/Program.cs`:

1. `Build/Toml` lê o manifesto e `Cli/BuildPlanner` ordena os módulos (dependências primeiro).
2. Módulo `dotnet`: `Dotnet/` abre os assemblies e monta a árvore de namespaces e tipos.
3. Módulo Tq: cada subpasta vira um namespace, o `Syntax/Parser` lê cada `.tq`, o
   `Semantics/TreeLower` converte para a IR e o `Semantics/ReferenceBinder` resolve imports e nomes.

`[build.toml]` é o caminho do arquivo de build (padrão: `./build.toml` do diretório atual). Os caminhos dentro do arquivo são relativos ao
diretório dele, de onde quer que o compilador rode:

```
cd Tq
dotnet run --project ../Tqc.csproj -- build_toml                       # ./build.toml
dotnet run --project ../Tqc.csproj -- build_toml Resources/build.test.toml
```

### `import`: um arquivo de build por módulo

Em vez de declarar todos os módulos num só arquivo, cada um pode ter o seu e o `build.toml` principal os importa:

```toml
# build.toml
import = ["./Model", "./Lib/Json/build.toml"]

[[module]]
    name = "App"
    path = "./App"
    dependencies = [ "module : Model", "module : Json", "module : Std" ]
```

```toml
# Model/build.toml
[[module]]
    name = "Model"
    path = "./"
    dependencies = [ "module : Std" ]
```

- Cada entrada é um arquivo `.toml` ou uma pasta (que é lida por `build.toml`). Os caminhos são relativos ao arquivo que importa, e o `path` dos módulos do arquivo importado é relativo a ele (aceita `res://`).
- Os módulos e os pacotes `nuget` do arquivo importado entram no build como se estivessem declarados no principal. `[project]`, `out-dir` e `cache-dir` de um arquivo importado são ignorados: valem os do arquivo que é compilado. Um arquivo importado pode ter o seu próprio `import`.
- É erro importar o mesmo arquivo duas vezes (também por um ciclo), declarar dois módulos com o mesmo nome, ou pedir a mesma biblioteca do NuGet com versões diferentes.

### Nomes de módulo com pontos

O nome de um módulo é um caminho: `Tqc.Build.Toml` é o namespace `Toml`, dentro de `Build`, dentro de `Tqc`.
Os módulos que estão no escopo (o que está sendo compilado e as dependências) formam uma árvore só, então
`Tqc`, `Tqc.Syntax`, `Tqc.Build` e `Tqc.Build.Toml` não colidem: `Tqc` é um namespace com o que o módulo `Tqc`
declara mais os namespaces `Syntax` e `Build`. Dá para escrever `from Tqc.Build import { Manifest }` ou `Tqc.Build.Manifest`.

- Só o que está em `dependencies` entra no escopo, como antes.
- Duas declarações com o mesmo nome no mesmo namespace mesclado são erro (inclusive um membro do módulo `Tqc` com o nome
  `Syntax`, quando existe o módulo `Tqc.Syntax`). Namespaces com o mesmo nome se juntam.
- `@internal` vale para o módulo inteiro pelo nome completo: `Tqc.Syntax` não enxerga o `@internal` de `Tqc`.
- No .NET nada muda: o assembly leva o nome do módulo e os namespaces seguem a árvore.

### Atributos virtuais

Atributos que o compilador infere e anexa a um membro; ninguém os escreve. Ficam em `TqFunction.VirtualAttributes` (`VirtualAttributes`, cada um com o
motivo) e aparecem no `--dump-ir` como `; @readonly (inferred: ...)`. Servem de resumo para outras inferências e, depois, para o LSP.

- `@readonly`: o método não escreve em `this` nem em nada alcançado por ele. Escreve quem atribui (`x = ..`, `this.a.b = ..`, `this.itens[i] = ..`),
  usa `++`/`--`, faz `destroy` ou toma o endereço (`&`) de um lugar que começa em `this`, ou chama nele um método que não é `@readonly`.
  Escrever em outro objeto (`outro.valor = 1`) ou ler campos dele não conta. Chamar um método .NET conta como escrita (não se sabe o que faz),
  salvo os getters (`get_X`) e os que o metadado marca com `IsReadOnlyAttribute` (o `readonly` de um membro de struct do C#, ou qualquer método
  de instância de uma `readonly struct`, como `TimeSpan.Negate()`); os intrínsecos (`unwrap`, `value`, ...) só leem.
  No .NET gerado, o método de uma struct por valor que é `@readonly` leva `IsReadOnlyAttribute`: para o C# ele é um membro `readonly`.
- `@mutates`: o contrário, com o motivo ("assigns to 'value'", "calls 'bump', which is not @readonly").
- Calculados em `ReadOnlyInference`, ao fim da checagem do módulo: todo método começa `@readonly` e perde o atributo até nada mudar, então a recursão
  (direta ou mútua) funciona. Os métodos de módulos de que o atual depende já vêm com o atributo.
- Ainda não: o LSP não mostra (o índice dele vem da sintaxe, não da IR), e nada usa o atributo ainda; o `const` profundo e o estreitamento de
  caminhos (`a.b.c`) vêm depois (plano em `design/const-profundo-escape-borrow.md` do projeto).

### `res://`

A pasta `Resources` (a stdlib em `Lib/Std`, os exemplos e os testes) é copiada para ao lado do executável do compilador, tanto no build
quanto no `dotnet publish`. No `path` de um módulo do build file, `res://` é substituído literalmente pelo caminho completo dessa pasta
(`<pasta do tqc>/Resources`), então qualquer projeto usa a stdlib instalada com o compilador, sem uma cópia local:

```toml
[[module]]
    name = "Std"
    path = "res://Lib/Std"
    dependencies = [ "module : Dotnet" ]
```

A pasta é copiada inteira, menos o que é saída de build (`.tq-out`, `.tq-cache`). Só o `path` de módulos Tq entende `res://`.

### Assemblies .NET fora do framework e pacotes do NuGet

- Um assembly dado por caminho (`"dotnet : Extern/Foo.dll : 1.0.0.0"`) e os assemblies de pacotes do NuGet são copiados para `out-dir`
  (`.tq-out`) junto com os módulos emitidos, que os encontram ao lado. Os assemblies do framework (referência por nome, como
  `System.Runtime`) não são copiados: o runtime já os tem.
- Os pacotes são declarados em `[[nuget]]` e usados por nome em um módulo `dotnet`:

```toml
[[nuget]]
    name = "Silk.NET.Windowing"
    version = "2.22.0"
    # source = "https://api.nuget.org/v3-flatcontainer"   # opcional: servidor (flat container) ou uma pasta com .nupkg

[[module]]
    type = "dotnet"
    name = "Silk"
    dependencies = [ "nuget : Silk.NET.Windowing" ]
```

  O pacote e as dependências dele são baixados (nuget.org por padrão) para `.tq-cache/packages/<nome>/<versão>` na primeira vez e
  reaproveitados depois, até sem rede. A versão do pacote do build file é exata; a de cada dependência é a menor que o
  pacote aceita (a menor existente, se aquela não existir) e, se dois pacotes pedem versões diferentes, a maior. Dos
  assemblies de um pacote vale a pasta `lib/<framework>` mais nova compatível com o alvo (o alvo é o maior runtime instalado, a partir do .NET 10, ou menor; depois `netcoreapp`, depois
  `netstandard`); dependências que o framework já tem (`System.*`) não são baixadas. Ainda não há lockfile nem assets nativos (`runtimes/`).

## Publicação

`.github/workflows/release.yml` roda **só quando uma release é publicada** no GitHub e anexa a ela o compilador (`tqc`) para **.NET 10 e .NET 11**, em **linux-x64** e
**win-x64** (quatro pacotes). Cada pacote é um `dotnet publish` do `Tqc.CLI` com `-p:TargetFramework=net10.0|net11.0` (vale para todos os projetos), dependente do
framework: precisa do runtime do mesmo .NET instalado, e o compilador gera programas para o maior .NET instalado na máquina (`DotnetInstallation`). Antes de empacotar, o
job compila `Resources/build.tests.toml` com o compilador publicado e roda os testes da linguagem (ele precisa achar `Resources` e `Tq.Runtime.dll` ao lado). A tag da release
é a versão (`v1.2.3` ou `1.2.3`), e os arquivos anexados são `tqc-<versão>-<tfm>-<rid>.tar.gz|zip` e `SHA256SUMS.txt`. Pull requests e pushes não disparam nada.

## Language server

`tqc lsp` is a language server (LSP over the standard input and output). The protocol is in its own project, `Src/Protocols/Tqc.Lsp.Protocol` (JSON-RPC with `Content-Length` framing, the types of the messages and `LanguageServer`, the base with the lifecycle and the synchronization of documents), and the server of Tq is in `Src/Tqc.CLI/Lsp`.

- **Diagnostics:** when a file the editor has open changes (after 300 ms with no more changes), the project is analysed as `build_toml` does, up to the type checking, using the text the editor has in place of the files on disk; the errors are published for the file where they are, and cleared when fixed. The project is the nearest `build.toml` above the file, or the file of `tqc lsp --build-file=path`.
- **Semantic tokens:** `textDocument/semanticTokens/full` colors each name by what it is: namespace, type, struct, function, method, parameter, variable or property (with the `declaration` modifier where it is declared). The declarations come from the syntax tree; the uses come from what the compiler resolved (`ReferenceRecorder`, filled by the binder and the type checker only while the server has one installed). The request waits for the analysis of the text just sent, and is empty while the syntax has errors. Keywords, literals and the types of the language are left to the grammar of the editor.
- **Hover, go to definition and outline:** `textDocument/hover`, `textDocument/definition` and `textDocument/documentSymbol`. `SymbolCollector` builds, for each file, the declarations (from the syntax tree, with the header as it is written: `func f(int a) int`) and the uses of names (from the `ReferenceRecorder`) that lead to them, across files and modules; the outline lists the structs, typedefs, functions, methods, fields and properties of the file. A name of .NET (or a namespace) has a hover with what it is, and no definition. A variable or constant (a local, a field, what a `for` declares) says its type, written or taken from its value, from what the type checker found: `(variable) i32 x`, `(constant) int answer`, and a call says only the overload that it chose (not all the functions with that name). The outline and the names of the last analysis with no syntax errors stay while a line is half written.
- **Inlay hints:** `textDocument/inlayHint` shows, inside the code, the type of a variable or constant whose type is not written (`let x = 1` is shown as `let i32 x = 1`, the type before the name as when it is written; also what a `for` declares and fields) and the name of the parameter before each argument of a call or of a `new` (`area(width: 3, height: 4)`). The types are the ones the type checker found (`DeclaredSymbol.Type`); the names are recorded by the checker when it picks the overload (`ReferenceRecorder.ArgumentNames`), and an argument that is already written as the name of its parameter, the types of a generic function and the extension methods of .NET have none.
- **Completion of members** after a `.`: the fields, properties and methods of a value (including what its struct extends), the
  static members of a type, and the members of a namespace, as far as the code at the cursor can reach them. The server reads the
  project again with the position of the cursor: the lexer gives the parser a special identifier for the member being typed
  (empty, as in `holder.` at the end of a line, or half typed), so the parser stops there instead of taking the next line as the
  name, and the binder and the type checker list the members of the left side instead of reporting a missing member.
- **Not yet:** completion of names that are not after a `.` (locals, functions, types, keywords), and of the members of slices and
  arrays; a `.` inside a call that is not closed yet is a syntax error, so it has no suggestions until the `)` is there.
- The standard output belongs to the protocol, so in this mode `Console.Out` is redirected to the error output.

## Símbolos de depuração (PDB)

Cada módulo emitido (`Nome.dll`) ganha um `Nome.pdb` portável ao lado (`PortablePdbWriterProvider` do Mono.Cecil, `CecilBackend.Write`); `Tq.Runtime.dll` não tem. É o que faz um stack trace do .NET mostrar `in arquivo.tq:line N` e o depurador parar nas linhas do `.tq`:

- **Documentos:** o caminho completo de cada `.tq` e o SHA-256 do seu texto (`ModuleEmitter.DocumentFor`), para o depurador saber que o arquivo que mostra é o que foi compilado.
- **Pontos de sequência:** um por instrução do Tq, na primeira instrução do seu código (`BodyEmitter.EmitStatement`, `BodyEmitter.Debug.cs`); `if` e `while` marcam a condição (o `while`, a cada volta); a destruição que o compilador insere no fim de um bloco (`IrDestroy`) é marcada como oculta (o depurador passa direto). Os pontos vão em ordem de código. O intervalo de cada ponto é o `span` do nó da instrução, do primeiro ao último token.
- **O `}` de um bloco** (`IrBody.EndLocation`) é um ponto de parada, onde o cleanup do bloco está: um `nop` próprio (ou a primeira destruição de variável do bloco, que fica sob o `}`; os `defer` têm o seu lugar, e depois deles o `}` volta para a destruição seguinte). Vale para o fim de cada função e escopo que pode ser alcançado (não depois de `return` ou `break`); o `}` de um `catch` fica onde o `catch` termina, e o de um `match`, onde o `match` termina. Uma instrução que tem um bloco dentro (`let x = f() catch { ... }`) marca só o que vem antes do bloco (até o `{`): as instruções do bloco têm as suas linhas, e um intervalo que as contivesse é o que o depurador acharia para elas (por isso não dava para pôr breakpoints num `catch`).
- **Variáveis e escopos:** o nome de cada variável do programa (não as temporárias do compilador) e o bloco `{ }` em que vale: um escopo por bloco que declara variáveis (ou que tem um bloco com variáveis dentro), da primeira à última instrução do bloco; os parâmetros têm o nome no próprio `.dll`. Uma variável `[N]T` na stack aparece como o ponteiro para o bloco.

- **Assemblies para depuração:** `tqc build_toml ... --debug` marca cada assembly com `[assembly: Debuggable(Default | DisableOptimizations)]` (o que o C# faz em Debug): o JIT não otimiza o código e o depurador do .NET para nos breakpoints dos `.tq`. Sem a flag a saída é a de sempre; os `.pdb` saem nos dois casos. Com `--debug`, cada array local (`[N]T`) aparece no depurador como um `Slice<T>` com o nome da variável (em vez de um ponteiro pro primeiro elemento), e todo `Slice<T>` é mostrado como `Length = N` com os elementos listados ao expandir.

## O módulo Std do compilador

Os tipos primitivos não são intrínsecos: o compilador cria o módulo `Std` (`IR/ProgramMembers/Primitive/CompilerStd.cs`),
que existe mesmo sem uma biblioteca Std no `build.toml`.

- `Std.Types`: `Bool`, `Char`, `String`, `Void`, `Opaque`, `NoReturn`, `Label`, `Type`, `AnyType`, `Error` e os genéricos
  `Integer(bool signed, int bitSize)`, `NaturalInteger(bool signed)`, `NativeInteger(bool signed)`, `Float(int bitSize)`.
- `Std.Memory`: vazio por enquanto.
- As keywords (`i32`, `u8`, `int`, `iptr`, `f64`, `bool`, `string`, `error`...) são aliases desses membros, como `int` em C#, e valem em
  qualquer arquivo. Escrever `Std.Types.Integer` diretamente exige o import.
- Se o projeto tiver um módulo chamado `Std`, ele é fundido com o do compilador: namespaces iguais se unem e um nome
  declarado dos dois lados é erro (`Semantics/StdMerger.cs`).
- O analisador só guarda as assinaturas genéricas (`struct X(...)`). Cada aplicação, como `Integer(true, 32)` ou a keyword
  `i32`, vira uma entrada da `GenericInstanceTable` (um `GenericInstance`, que é um `IStruct`) e é referenciada como
  qualquer struct. Aplicações com a mesma definição e os mesmos argumentos literais compartilham a entrada. Os argumentos
  ficam como escritos; a avaliação e a criação do tipo concreto vêm depois.

## Overloads

Depois do binding, `Semantics/TypeChecking` tipa as expressões (`TqModule.Types`) e troca cada chamada a um grupo de
funções por uma chamada a uma única função (`FunctionTypeReference`), convertendo os argumentos com `IrConvert`.

- Correspondência exata vence. Sem ela, só alargamento sem perda é implícito (`i16`→`i32`, `u8`→`i16`, `f32`→`f64`);
  qualquer outra conversão exige `as`.
- Um literal inteiro prefere `int`, depois `uint`. Se só sobram tipos `iN`/`uN`/`iptr`/`uptr`, a chamada é ambígua e o
  literal precisa de tipo explícito (`5 as i32`).
- Se faltar informação de tipo (de um argumento ou parâmetro), a chamada fica sem resolver, sem erro.
- Sem overload aplicável, ou com mais de um empatado, é erro de compilação.
- O tipo de retorno desempata, só entre overloads que aceitam os argumentos igualmente bem (os argumentos vêm primeiro). O
  contexto da chamada diz o que se faz com o valor: um statement que o descarta prefere o overload que retorna `void`; `let T x = f()`
  e `return f()` preferem os que retornam `T` (exato antes de com conversão) e descartam os que retornam outra coisa. Retorno
  desconhecido (genérico) serve, mas não é o melhor. O mesmo vale para o valor inicial de um campo, para `x = f()`, para
  `f() as T` e para `try f()` (aí só servem os que retornam `!T`, que contam como `T`). Sem nenhum `void`, um valor
  descartado prefere o `!void`. Nos demais lugares (argumento de outra chamada, operandos) não há contexto, e o empate
  continua sendo ambiguidade.
- No assembly (`Backend.Cecil/ModuleEmitter.Signatures.cs`), as assinaturas que o .NET ou o C# não distinguem mudam:
  - Parâmetros que são o mesmo tipo no .NET (`f(int)` e `f(i32)`): o de tipo com tamanho mantém o nome, o outro leva os
    tipos no nome (`f__int`). Uma função sem esse conflito não muda.
  - Overloads que só diferem no retorno: os que retornam um valor passam a recebê-lo por um último parâmetro `out`
    (`f(i32) string` vira `void f(int, out string)`). Uma referência (`*S` de struct por valor) continua no retorno.
  - O que ainda colide (`f() int` e `f() i32`) leva o retorno no nome (`f__int`).
  - Quem sobrescreve ou implementa uma função usa o nome e a forma dela. Membros de interfaces e classes do .NET não mudam.
- Duas funções de mesmo nome no mesmo namespace, struct ou typedef (ou dois construtores de uma struct) com os mesmos
  parâmetros e o mesmo retorno são erro de compilação, mesmo sem nenhuma chamada. Nomes de parâmetros e atributos não
  diferenciam; `f(type T, T v)` e `f(type U, U v)` são a mesma assinatura.
- Funções com `@implicitConvert` (um parâmetro, um retorno) registram uma conversão implícita; o argumento passa por
  uma chamada a elas, com custo maior que o alargamento. Só valem para código que alcança a função.
- `@onset` torna um tipo observável: se o tipo de `a` tem uma função `@onset` (um parâmetro) que aceita `v`, então
  `a = v` vira `a.f(v)` (`player.health = 80` é `player.health.change(80)`). Vale para campos, acessos e variáveis já
  declaradas; a declaração (`let`/inicializador de campo) inicializa e não chama. Sem overload `@onset` aplicável (por
  exemplo, atribuir um `Health` a um `Health`) a atribuição é a comum, e dentro da própria função `@onset` também, para
  que ela consiga guardar o valor. Com vários, vale a escolha de overload das chamadas. `@onset` herda do tipo base.

## Atributos e acesso

O lowering guarda os atributos de cada campo, função e struct (`Attributes`). Os atributos da linguagem estão em
`Semantics/Attributes/BuiltinAttributes.cs`, que valida o alvo, os argumentos e as combinações contraditórias
(`@public @private`, `@inline @noInline`...). Um atributo desconhecido (como `@readonly`) é guardado sem erro, já que
atributos definidos pelo usuário ainda não existem. A referência escreve `@allowAcessTo`/`@denyAcessTo`; a grafia
correta também é aceita.

Acesso (`Semantics/Access/`), verificado ao resolver nomes e `a.b`, e ao escolher overloads:

- `@public`: qualquer código. `@internal`: código do mesmo módulo.
- Sem atributo, o membro é `@private` (menos o construtor, que é `@public`): só o código do mesmo namespace, em qualquer arquivo dele. Namespaces aninhados
  não alcançam.
- `@allowAcessTo(A.B)` recebe o próprio membro (namespace ou struct, ou um array deles: `@allowAcessTo([A, B.C])`) e
  deixa entrar o código dentro dele, inclusive o dos namespaces aninhados; `@denyAcessTo` o barra, mesmo que o resto
  permita. O binder resolve esses argumentos numa primeira passada (atributos) antes de resolver os corpos, e
  `MemberAccess.Allowed/Denied` guarda os membros, não nomes.
- Membros de struct e typedef pertencem ao namespace do tipo.
- Membros .NET e os criados pelo compilador (`Std.Types`) são abertos.

## Arrays, structs e typedefs

- `[a, b, c]` vira `IrArray`; o tipo é um array `[3]T` do tipo comum dos elementos (literais inteiros dão `[3]int`; numa
  declaração com tipo, `let [3]u8 x = [1, 2, 3]`, os elementos ganham o tipo dela).
- **`match`** (`MatchExpressionNode` → `IrMatch`): `match v { case 1, 2 => a   case 3 => { ... }   default => b }`. As arm, uma expressão ou um bloco,
  cada padrão é comparado como `v == padrão` (um literal ganha o tipo de `v`). **o `match` precisa de `default` ou ser exaustivo**, sendo valor ou statement (`true` e `false` de um `bool`, ou todos os valores de um inteiro com tamanho, como os 256 de um `u8`, dispensam o `default`); o `default` vale
  quando nenhuma outra arm serve; a ordem das arms não significa nada (o `default` pode ficar no topo ou no meio), por isso o mesmo valor
  literal em duas arms é erro.
  O checker põe o valor numa variável escondida (`SubjectLocal`) e guarda em cada arm as condições (`Conditions`); o backend gera os saltos.
  Como valor, uma arm pode ser um bloco que dá o valor com `break <valor>` (como no `catch`: o `break <valor>` vale para o `match` ou `catch` mais interno, e um `break`
  sem valor continua sendo o do laço); o fim do bloco não pode ser alcançável sem um valor (`break <valor>`, `return` ou o `break` de um laço). O tipo é o que as arms e os
  `break <valor>` têm em comum. Como statement as arms são blocos como sempre (um `break <valor>` ali vai para o `catch` em volta, se houver). Ainda não: guardas.
  - **Strings** e **typedefs (enums)** são comparados com `==`: `case "a", "b" =>` e `case Nivel.info =>`. Um typedef é exaustivo quando
    todos os seus casos nomeados aparecem (sem casos numéricos sem nome); o mesmo caso em duas arms é erro.
  - **Tipos**: um padrão que é um tipo (`case Foo =>`, `case Foo f => f.x`) testa se o valor é um `Foo` (`isinst`; value types são
    boxed antes) e `f` é o valor como `Foo`, visto só na arm (um nome só vale com um único tipo). Se o próprio valor do `match` é um
    `Type` (`match T { case i32 => ... case string => ... default => ... }`, parâmetro de função genérica), compara-se o tipo
    (`typeof(T) == typeof(X)`, via `ldtoken`): o `Type` nunca fica guardado em runtime (`IrTypeTest`). Tipos não entram na exaustividade.
- **Arrays e slices.** `[N]T` (`IrArrayTypeModifier`/`ArrayTypeRef`) é memória pré-alocada com `N` fixo na compilação (um literal, um `const` ou uma operação entre eles: `[2 * 4]int`, `[tamanho]int`; o binder
  dá o valor, e um `const` precisa estar declarado antes e ter valor constante; o `[` precisa estar colado a um tipo: `[5]int`). Atribuir a um array **escreve os elementos** (`numbers = [60, 70]` é um `memcpy`, não troca
  a referência); declarar com outro array (`let [2]int b = a`) faz uma cópia. `[]T` (`SliceTypeRef`) é uma referência a um array, sem tamanho
  estático. `&array` (`IrAddressOf`) dá o slice que o enxerga, e `a[i..j]` (`IrRange`, **o fim não entra**; `a[..j]` e `a[i..*]` também, sem passo) dá um slice da parte;
  o que se escreve por um aparece no outro. Um array não vira slice sozinho: é preciso o `&` (`&[1, 2]` também vale).
  No .NET, um `[N]T` **local** cujos elementos não guardam referência (inteiros, floats, structs de valor...) é um bloco da pilha: `localloc` no prólogo do método (então um laço não faz a pilha crescer), zerado a cada declaração, e `&a`/`a[i .. j]`
  são um `Tq.Slice<T>` sobre o bloco (sem cópia); `let b = a` e `a = [..]` copiam para dentro (`Slice<T>.CopyTo`). Campos, globais e locais cujos elementos são referências (`[2]string`) continuam `T[]` gerenciado; `[N]T` de elementos sem referência como **parâmetro ou retorno** é um struct `[InlineArray(N)]` (`Tq.Generated.InlineArray_N<T>`: uma struct genérica por tamanho, com o tipo do elemento como argumento, `ModuleEmitter.InlineArrayOf`) passado por valor: o argumento (bloco da stack, `T[]` ou slice) é copiado para dentro dele
  (`EmitIntoInlineArray`, `Slice<T>.CopyTo`), então o que a função altera não aparece no chamador; dentro da função o parâmetro é um bloco (o endereço da própria cópia) e `p[i]`, `p.len`, `&p` e `p[a .. b]` funcionam como num local. O que a função devolve é lido por um slice sobre uma cópia temporária do chamador
  (`EmitInlineArrayView`, vale até a função terminar; `&f()` ainda não é aceito pelo verificador de tipos). Com elementos que guardam referência continua `T[]`.
  **Acesso sem cópia:** `a[i]` de um bloco (stack, campo ou parâmetro) é `UnsafeOps.At<T>(ptr, i, N)` (inline, com checagem de limite) em vez de criar um `Slice<T>` a cada acesso; `a.len` de um array é a constante `N` do tipo; `s[i]`/`s.len` de um slice que é variável usam o endereço da própria variável (`ldloca`/`ldarga`), sem copiá-la; `x == null` e `x ?? y` de um `?T` variável usam o endereço dela; um literal de constantes que preenche um array (`let [4]i32 a = [1, 2, 3, 4]`, `return [7, 8, 9]` de `[3]T`) é gravado direto no bloco ou no `InlineArray`, sem criar o `T[]` para copiar (elementos que não são constantes, como `a = [a[1], a[0]]`, são avaliados todos antes); e uma função não ganha o `throw` de "terminou sem retornar" quando já termina em `ret`/`throw`.
  **Campos:** um campo `[N]T` **público** (global/`@static` ou de instância, elementos sem referência, não `const`) é o próprio `InlineArray_N<T>` (zerado desde o início, sem alocar no construtor); `p.campo[i]`, `.len`, `&p.campo` e `p.campo = [..]` usam o endereço do campo (`ldflda`/`ldsflda`) preso por uma variável `pinned` durante o método, então não há cópia
  (um slice guardado depois do método é unsafe, como o escape da stack). Um campo `[N]T` que **não** é público continua um `T[]` criado uma vez, agora `readonly` (a atribuição escreve nos elementos).
  Fora isso, `[N]T` é um `T[]` e `[]T` é um `Tq.Slice<T>` (memória gerenciada, um `Memory<T>`, ou memória bruta, ponteiro e tamanho); ao chamar um método .NET que pede `T[]` o slice vira o array: **o próprio array** se o slice é o array inteiro
  (`Slice<T>.AsArray`, `MemoryMarshal.TryGetArray`: o .NET escreve de volta no slice e nada é copiado) e **uma cópia** se é só uma parte ou se é memória bruta e um `T[]` que o .NET devolve vira `Slice<T>`. Um campo de array sem valor (`let [5]int valores`) ganha a memória no construtor (de instância) ou no inicializador do tipo
  (de namespace/`@static`). Ainda não: parâmetros de array por valor (copiar ao chamar).
- Struct: campos, funções (overloads em grupo), `constructor`, `destructor` e `extends` (`TqStruct`, `TqConstructor`,
  `TqDestructor`). Dentro dele valem os parâmetros genéricos, os membros herdados, os próprios e `this`.
  `extends` aceita qualquer struct, escrito em Tq ou vindo do .NET (os membros herdados de classes .NET também são
  alcançados); um struct genérico precisa dos argumentos (`extends Base(i32)`). Herdar de si mesmo, direta ou
  indiretamente, é erro.
- Valor e referência: tudo em Tq é por valor, também com herança. `@refonly` faz um struct de Tq ser sempre por
  referência; vale automaticamente para classes .NET e para quem herda de um struct `@refonly` ou de uma classe .NET
  (`Semantics/TypeChecking/StructSemantics.cs`). O tipo de um struct por referência é `ReferenceTypeRef(T)`, em
  declarações, parâmetros e no resultado de `new`. `@valueOnly` e `@referenceOnly` são aceitos mas ignorados.
- `new T(args)`: o type checker escolhe o construtor pelas mesmas regras dos overloads (conversões, literais,
  ambiguidade) e o guarda em `IrNew.Constructor`, com os argumentos convertidos. Construtores de Tq são `@public` por
  padrão (os outros membros são `@private`). Struct de Tq sem construtor é criado sem argumentos. Construtores não são herdados.
  Instâncias genéricas ficam sem escolha, para o backend; um struct .NET sem construtor declarado é criado sem argumentos.
- Typedef: `typedef Nome { }` ou `typedef(T) Nome { }`, com `case 1, 2`, `case nome` e `case nome = valor`, além de
  campos e funções (`TqTypedef`, `TqNamedCase`). `Nome.caso` é uma referência direta ao caso.
- Ainda não suportado: intervalos em `case` (`1..5`), propriedades, `@protected`.

## Statements, operadores e membros por valor

- Lowering: `if`/`elif`/`else` viram uma cadeia de `IrIf` (o `else` é o próximo `IrIf`); escopos aninhados viram `IrBody`.
  Operadores binários e unários (`IrBinary`, `IrUnary`), índice (`IrIndex`), `*T` (`Ref(T)`),
  literais decimais e `true`/`false`. `a += b` vira `a = a + b` (o alvo é avaliado duas vezes) e `-1` é um literal só.
- Operadores: os dois lados precisam ter um tipo em comum (o mesmo; o numérico ao lado de um literal; o maior, se o outro
  alarga sem perda); senão é erro e pede `as`. Comparações dão `bool`. `if` exige `bool`. `!` exige `bool`.
- `valor.nome`: o membro é procurado no tipo do valor, incluindo o que o tipo estende; o acesso é verificado e o
  `IrAccess` passa a apontar para o membro. Em tipos que listam seus membros, um nome inexistente é erro.
- `valor.f(args)`: os overloads do grupo (só métodos de instância, sem `@static`) são resolvidos como numa chamada comum,
  e o receptor continua no `IrAccess`. Uma função única também é checada e tem os argumentos convertidos.

## Operadores, índices e decimais

- Strings só operam com strings: `string + string`, comparações e igualdade entre strings; qualquer mistura
  (`string + char`, `string + int`) é erro. Booleanos e outros tipos só têm igualdade; aritmética pede números.
- Um literal ao lado de um número com tamanho precisa caber nele (`x + 300` com `x: i8` é erro). Um literal inteiro
  não vira float implicitamente (escreva `2.0`).
- Literais decimais têm o tipo `ComptimeDecimalTypeRef`: viram `f64` quando nada pede outro float (`let a = 1.5`); em
  chamadas, `f64` tem prioridade e os outros floats empatam (pede tipo explícito, como nos inteiros).
- `@overrideOperator(Std.Math.Operator.Add)`: `Std.Math.Operator` é criado pelo compilador; os casos têm os nomes de
  `BinaryOperator`/`UnaryOperator` (`Add`, `Sub`, `Equal`, `Less`, `Not`, `Negate`, `Increment`...). Uma função fora de
  struct (ou `@static`) recebe todos os operandos; uma função de instância recebe o operando da esquerda como `this`.
  O operador embutido vale primeiro; a sobrecarga é usada quando ele não existe para os tipos. O resultado é uma
  chamada (`IrCall`) à função escolhida.
- `char` é um codepoint Unicode (`System.Text.Rune`). Literais: `'a'`, `'\n'`, `'\''` ou `'''`, `'\u{1F600}'` (um codepoint só). Só converte para/de inteiros com `as`
  (`c as u32`, `n as char`; um valor que não é codepoint válido lança exceção) e compara com `== != < > <= >=`. O `char` do .NET
  (`System.Char`, unidade UTF-16) é o tipo `char16`. Um `'` dentro de uma string de aspas duplas não precisa de escape (`"it's"`).
- `a[i]`: slices e strings aceitam qualquer inteiro (string é indexada por codepoint e dá `char`; custa O(n)); outros tipos usam funções `@indexerGet`
  (leitura) e `@indexerSet` (`a[i] = v`, os índices primeiro e o valor por último), que também são resolvidas como
  overloads e viram chamadas. Índices de tipos .NET ainda não são lidos.

## Valores contra tipos declarados

- Atribuição, `let T x = v`, inicializador de campo, valor padrão de parâmetro, valor de `case` (contra o tipo do
  `typedef(T)`) e `return` seguem a regra dos argumentos: só conversão sem perda é implícita (inclusive literal que
  cabe); o resto é erro e pede `as`. Quando há conversão, o valor vira `IrConvert` (ou uma chamada `@implicitConvert`).
- `return`: função sem tipo de retorno (e construtor/destrutor) não devolve valor; com tipo, `return` sem valor é erro.
  `!T` aceita um `T` (e `return` sem valor em `!void`). Tipos de retorno ainda não conhecidos (genéricos) não são checados.
- Uma referência a uma struct `@refonly` (ou classe .NET) vai onde se espera uma referência a algo que ela estende;
  quanto mais degraus, maior o custo no overload. Struct por valor nunca é "cortada" para a base.

### `Std.Memory.Allocator`

Uma interface especial: o compilador cuida das chamadas (`Allocator` e `GcAllocator` ficam no C#, em `Std/Memory/Allocator.cs`; `create` não é membro de nada).

- `allocator.create(T)`: cria um `T` no heap **sem chamar construtor**, tudo zero. Dá um `*T`.
- `allocator.create(T)(...)`: o segundo `(...)` é a chamada de um construtor de `T`, escolhido pelos argumentos como em `new`. Vira o `newobj` do próprio .NET (a única forma de
  chamar um construtor). Também dá um `*T`.
- Uma struct `@refonly` ou classe .NET é o próprio objeto (`GetUninitializedObject` sem construtor); uma struct por valor com `Box` (a que implementa um protocol, ou
  está numa hierarquia) vai dentro do `Box`. Uma struct por valor do .NET sem `Box` (como `TimeSpan`) ainda não pode ser criada no heap.
- Serve qualquer valor cujo tipo seja `Allocator`, `*Allocator` ou algo que o implemente (`GcAllocator`); a instância só é avaliada.

### Strings interpoladas para um handler

Uma string interpolada passada a um parâmetro cujo tipo é uma **struct de Tq marcada com `@interpolationHandler`** (com `literal` e `value`) não vira `string`: o compilador cria a struct (o *handler*) e
entrega as partes, uma a uma, na ordem. Nada é concatenado e nada vai para o heap: o handler é uma variável da função, que recebe as partes pelo endereço e é passada
por valor.

```tq
@interpolationHandler
struct LogHandler {
    @public constructor(int literalLength, int valueCount) { }
    @public func literal(string text) { ... }
    @public func value(i32 v) { ... }
    @public func value(string v) { ... }
}

func log(LogHandler h) { ... }

log("x=\{x}, nome=\{nome}!")
# => { let h = new LogHandler(10, 2); h.literal("x="); h.value(x); h.literal(", nome="); h.value(nome); h.literal("!"); log(h) }
```

- Sem `@interpolationHandler` uma struct nunca recebe interpolações, mesmo com `literal` e `value`; com ele, a falta de uma das duas funções é erro na própria struct.
- `literal` recebe cada trecho de texto; `value` cada valor, com o **tipo real** dele: o overload é escolhido como em qualquer chamada (ou um `value(type T, T v)` genérico).
- Se o handler declara construtores, o primeiro recebe `(int literalLength, int valueCount)`: os caracteres dos trechos literais e o número de valores. Sem construtores,
  é criado vazio.
- O handler é por valor (`H`), nunca `*H`: um `*S` de struct por valor é uma referência que pode ser guardada (fica num `Box` no heap), o contrário do que se quer aqui.
- Só vale em argumentos de chamada. Onde um `string` também é aceito (`f(string)` e `f(H)`), o handler vence; um texto sem `\{}` é sempre `string`, e `let s = "a\{x}"` continua `string`.
- `literal` e `value` não podem ser falíveis (`!T`): as partes são entregues em sequência, sem onde tratar o erro.
- `@interpolationArgs(...)` na função diz o que o construtor do handler recebe **depois** das duas contagens: `"this"` é o valor em que a função é chamada, outra string é o
  nome de um parâmetro (o argumento dado a ele), e qualquer outra coisa é uma constante avaliada no ponto da chamada. O handler pode, por exemplo, saber o nível de um `Logger`
  e **não fazer nada** quando ele está desligado:

```tq
@interpolationArgs("this", "level")
@public func log(Level level, LineHandler line) { line.end() }

@interpolationArgs("this", Level.info)
@public func info(LineHandler line) { line.end() }

# constructor(int literalLength, int valueCount, Sink sink, Level level)
```

  O receptor e os argumentos nomeados são avaliados de novo para o handler: devem ser variáveis ou constantes.

## Herança, protocols e `@virtual`/`@override`

`Semantics/Inheritance/InheritanceChecker.cs`, depois que `extends` está resolvido:

- `@final`: não pode ser estendida. `@final` e `@abstract` se contradizem.
- `protocol Nome { ... }` (funções sem corpo, como `func g() T`) (as interfaces de Tq; antes `@interface struct`, que agora é erro): sem campos,
  construtor nem destrutor; só estende protocols (ou interfaces .NET), e não aceita `@final`/`@abstract`/`@refonly`. Uma struct
  implementa um protocol estendendo-o (só há um `extends` por struct); as funções sem corpo precisam ser implementadas.
  Uma struct implementa protocols com `implements`, quantos quiser (`struct Foo extends Base implements A, B(i32) { ... }`; o `extends` vem antes);
  as funções que implementam são marcadas `@override`, e tudo o que o protocol pede (e o que os protocols que ele estende pedem) tem de ser
  implementado, ou a struct é `@abstract`. Uma struct (por valor ou `@refonly`) vai onde um protocol que ela implementa é esperado; no .NET ela
  implementa a interface, e uma struct por valor é encaixotada (uma cópia). Struct por valor que estende outra não herda os protocols da base.
  `&x` de uma variável, parâmetro ou campo de namespace que é uma struct por valor (Tq ou .NET) vai onde um `*Protocol` que ela implementa é esperado: de uma
  variável é uma referência de verdade (a struct mora numa caixa), de um campo de namespace é, por enquanto, uma cópia (igual para quem não tem estado,
  como os leitores e escritores do `Std.Console`).
  Um protocol não usa `implements`: estende outros com `extends`.
  Internamente um protocol é um `TqStruct` com o atributo `Interface` posto pelo `TreeLower` (`StructDeclarationNode.IsProtocol`).
- Struct `@abstract` e protocol não podem ser criados com `new`. Função sem corpo nelas é abstrata.
- `@virtual`/`@override`: só em função de struct e nunca com `@static`. `@override` troca uma função de mesmo nome e
  mesmos parâmetros/retorno que seja `@virtual`, `@override` ou abstrata, e precisa de corpo. Uma função com a
  assinatura de uma sobrescrevível, sem `@override`, é erro. Em base .NET a assinatura também é comparada, e só métodos virtuais, abstratos ou de interface podem ser sobrescritos.
- Uma struct que não é `@abstract` nem protocol precisa implementar toda função sem corpo que herda, inclusive os
  métodos abstratos de classes e interfaces .NET.
- Um só mecanismo para Tq e .NET: `IObjectType` (`IsAbstract`, `IsInterface`, `IsFinal`, `IsReference`; structs, interfaces e typedefs) e `IMethod`
  (`IsStatic`, `IsAbstract`, `CanBeOverridden`). Em Tq vêm dos atributos (`@abstract`, `protocol`, `@final`, `@refonly`,
  `@virtual`, `@override`); em .NET, dos metadados. O verificador de herança, o `new` em tipo abstrato, a conversão
  para a base e o "por referência" só usam essas interfaces.
- Assinaturas: `FunctionSignature.Of(função)` serve para Tq e .NET e dá os tipos dos parâmetros e do retorno; um tipo
  desconhecido combina com qualquer outro. `IsSameAs` (parâmetros e retorno) e `HasSameParametersAs` substituem as
  comparações à mão; o overload e o tipo de retorno de uma chamada também passam por ela.

## Funções com `=>`

Uma função pode ter por corpo uma expressão, depois de `=>`:

    func dobro(i32 a) i32 => a * 2      # devolve a * 2
    func saudar() => print("oi")        # sem tipo de retorno: a expressão é executada e nada é devolvido

Com tipo de retorno é um `return` da expressão (convertida ao tipo declarado); sem tipo, a função é `void` e o valor da
expressão, se houver, é descartado. O tipo de retorno nunca é inferido. Funciona em namespaces e em structs; `=> { ... }` não existe,
para um bloco use `{ ... }`. As propriedades `let nome => valor` seguem a mesma notação.

## Intervalos

```
início..fim          início..fim:passo
..fim                ..fim:passo
início..*            início..*:passo
```

- O fim não entra: `0..10` são 10 valores. Sem início, começa em 0; `*` diz que não há fim. O passo é um `int` (1 se não
  escrito), pode ser negativo (`5..0:-1`) e não pode ser 0 (erro de compilação se for literal, exceção se não).
- O valor é um `Range(T)` (`from Std.Types import { Range }`; no .NET, a struct `Tq.Range<T>`, que é um `IEnumerable<T>`).
  `T` é o tipo inteiro comum dos extremos, `int` se os dois são literais; um intervalo escrito num lugar que pede outro
  `Range(U)` ganha esse tipo, como um literal.
- `for i in 0..n` percorre um intervalo. Sem fim, vai até o último valor de `T`, sem dar a volta.
- `a[intervalo]` (um array ou slice) dá um slice da parte (`Slice<T>.Part`), com o intervalo escrito ali (`a[i..j]`) ou
  guardado num valor (`a[r]`). O intervalo não pode ter passo: escrito, é erro de compilação; num valor, um passo diferente
  de 1 é uma exceção. Os dois extremos escritos têm de ter o mesmo tipo.
- Entre as partes de um `while` o `:` é o do `while`; um intervalo com passo ali precisa de parênteses
  (`while let r = (0..10:2) : ...`).
- O `..` fica na linha onde o início termina, e o fim na linha do `..`.
- Ainda não: cortar `string`, intervalo como padrão de `case`, comparar
  intervalos e ler os extremos de um `Range(T)`.

## Laços: `while` e `break`

Três formas, conforme a spec; as partes são separadas por `:`:

```tq
while cond statement
while cond : passo statement
while let i = 0 : i < 5 : i++ statement
```

- A declaração exige `let` (`while i = 0 : ...` é erro). A variável existe só dentro do laço: a condição, o passo e o corpo a enxergam.
- A condição é testada antes de cada iteração e precisa ser `bool`. O passo roda depois de cada iteração.
- Um `{` depois da última parte é sempre o corpo, como em `if`; uma coleção literal na condição precisa de parênteses.
- `break` sai do laço mais próximo e só vale dentro de um laço.
- IR: `IrWhile(Declaration?, Condition, Step?, Body)` e `IrBreak`. `continue` não existe ainda.

## Argumentos de structs genéricas

`Integer(true, 8 * 4)` é avaliado ao ser ligado: literais, `-`, `!` e os operadores aritméticos e de comparação sobre constantes
(`ComptimeEvaluator`) viram uma constante, então `Integer(true, 8 * 4)` e `Integer(true, 32)` são a mesma entrada da
`GenericInstanceTable`.

- O número de argumentos tem de bater com o de parâmetros.
- Uma constante tem de caber no parâmetro: `bool` pede `true`/`false`; um inteiro pede um número inteiro que caiba no tipo do parâmetro; `string` pede texto.
- Divisão por zero e estouro em tempo de compilação são erros.
- Um argumento que não é constante (um tipo, um nome) é mantido como foi escrito.
- Ainda não: referências a `const` (o parser não guarda se o campo é `const`), chamadas de função em tempo de compilação (`@comptime`) e
  limites específicos de cada struct (por exemplo, quais valores de `bitSize` são válidos).

## Propriedades

```tq
struct Pessoa {
    let int idade { get; set }          # automática: a propriedade tem armazenamento próprio
    let nome { get = lerNome }          # o tipo vem da função (get: () -> T, set: (T) -> void)
    let int dobro {
        get { return this.idade * 2 }
    }
    let int nivel {
        get                              # vazio: lê o armazenamento
        set { field = Math.clamp(value, 0, 10) }   # `field` é o armazenamento
    }
    let int limite {
        get = lerLimite
        set { this.guardado = value }   # `value` é o valor atribuído
    }
}
```

- Os acessores ficam em linhas separadas ou separados por `;`. Cada um é vazio (`get`), definido por uma função
  (`get = f`) ou escrito ali (`get { ... }`).
- `get` tem a assinatura `() -> T` e `set` a assinatura `(T) -> void`. Uma função indicada (`get = f`) precisa ser de
  instância e ter essa assinatura; se houver sobrecargas, vale a única que serve.
- Sem tipo declarado, ele vem do `get` ou do `set` indicado por função. Um acessor vazio ou escrito no lugar exige o tipo.
- Ler `a.p` chama o `get` em `a`; `a.p = v` converte `v` ao tipo da propriedade e chama o `set`. O nome sozinho (`p`)
  dentro da struct usa `this`. `a.p += 1` vira `a.p = a.p + 1`.
- Um dos dois acessores, ou os dois, podem ser vazios (como no C# moderno), e o outro pode ser escrito. Dentro de um
  acessor escrito ali, `field` é o armazenamento da propriedade, do tipo dela; `field` só existe nos acessores.
- A IR **não declara** esse armazenamento nem gera corpo para o acessor vazio: `TqProperty.HasBackingField` diz que o
  backend precisa criar o campo (true se um acessor usa `field` ou se há acessor vazio numa struct que pode ser criada), e
  o acessor vazio sem corpo (`Body == null`) é implementado por ele.
- Uma propriedade vazia numa struct `@abstract` ou num protocol é abstrata: quem estende a struct declara uma
  propriedade de mesmo nome com o acessor (não precisa de `@override`).
- Uma propriedade no topo de um arquivo (namespace) ou marcada `@static` numa struct é estática: os acessores não têm `this`,
  o armazenamento é um campo estático e ela é lida e escrita pelo nome (`contador`, `contador = 1`) ou por `Tipo.contador`:

      @public let int contador { get; set }
      let string nome { get { return "tq" } }

- `let nome => valor` é uma propriedade só de leitura: o `get` devolve o valor. O tipo é opcional (`let i32 dobro => x * 2`);
  sem ele, é o tipo do valor. Com bloco (`let i32 p => { return 1 }`) o tipo é obrigatório. Não tem `set`.
- Ainda não: `@virtual`/`@override` em propriedades, `++`/`--` sobre propriedades.

### Indexadores de tipos .NET

As propriedades indexadas de um tipo .NET (`this[int i]`, `Item`) servem a `a[i]` e `a[i] = v`, com escolha de
sobrecarga pelos argumentos, como as funções marcadas com `@indexerGet`/`@indexerSet`. Elas não são alcançadas pelo nome.

## `const`

`const` é um modificador do tipo, não uma palavra à parte da IR: `const T x` é `let Const(T) x`, e `const x = v` é
`let Const(AnyType) x` (o tipo vem do valor). `Const(T)` é uma struct genérica primitiva (`Std.Types.Const`), criada pelo
compilador como `Integer` e `Float`.

- Vale para campos e locais (`const i32 myInt = 100`, `const myByte = 255`). Propriedades não podem ser `const`.
- Os valores de uma constante são os de `T`: `const x = 1` é usada como um `int`, e o valor é convertido para `T` na declaração.
- Depois da declaração, `x = ...`, `x += ...`, `x++` e `x--` são erros ("is a constant").
- Um campo `const` sem tipo só tem o tipo conhecido depois de a declaração ser verificada; usado antes disso (por
  exemplo, numa função declarada acima) seu tipo fica desconhecido e nada é checado.

## `Ref(T)`, `Failable(T)` e `Nullable(T)`

Como `Const(T)`, são structs genéricas primitivas (`Std.Types.Ref`, `Failable` e `Nullable`, parâmetro `type: Type`) e
cada aplicação é uma `GenericInstance` da tabela compartilhada; não há nó nem tipo próprio na IR.

- `*T` é `Ref(T)`. Uma struct por referência (`@refonly`, classe .NET, ou que estende uma) tem como tipo de valor `Ref(S)`,
  e uma classe nunca é lida fora de um nó `Ref`. Regra semântica (`TypeChecker.ReferenceOnly.cs`), não de sintaxe: um tipo escrito
  que denota uma classe sem `Ref` (`List(i32) x`, `[]Foo`, `?Foo`, argumento de genérico) é erro em parâmetros, retornos, campos,
  propriedades, locais com tipo e `as`; escreve-se `*List(i32)`. Não vale para `new X()`, `extends`/`implements` nem para o operando
  do próprio `*`. Protocols (`ProtocolTypeReference`) não entram. Membros de `Ref(T)` são os de `T`; o upcast entre
  referências e a mensagem de erro (`ref T`) usam `Std.Types.IsRef`.
- Parâmetros `ref`/`out` do .NET são `Ref(T)` (um ponteiro gerenciado). `&x` de uma variável ou parâmetro que é valor (`i32`, uma
  struct) dá o endereço dele: `dict.TryGetValue("k", &value)`. Só variáveis e parâmetros; campos e elementos de array ainda não.
- O que os tipos criados pelo compilador (`Std.Types`) sabem fazer é declarado neles como membros intrínsecos
  (`CompilerStd.DeclareIntrinsics`): `Nullable(T).unwrap()` e `.value`, `Failable(T).ignored()`, `.min` e `.max` de `Integer`,
  `NaturalInteger` e `NativeInteger`. `PrimitiveStruct` é um `IMemberContainer`; os membros são `IntrinsicMethod`/`IntrinsicProperty`
  (sem corpo; é a classe que os marca como intrínsecos). O TypeChecker os resolve como qualquer membro (overloads, `T` do receptor,
  erro de membro inexistente) e o backend intercepta a chamada ou a leitura (`BodyEmitter.EmitIntrinsic`) e faz o lowering; `.min`/`.max`
  viram `IrComptimeInt` do tipo. Ainda fora disso, como casos especiais: `.len`, os operadores e os pseudotipos `*T`/`?T`/`!T`.
- Métodos de extensão do .NET (`DotnetMethod.IsExtension`: estático com `[Extension]`, lido na importação): o importador
  (`DotnetModuleBuilder.RegisterExtensions`) registra cada um, sem parâmetros de tipo próprios, em `DotnetMethodGroup.Extensions` do tipo do
  primeiro parâmetro, qualquer que seja o namespace importado; quem herda do tipo (`IWindow` de `IView`) os vê pela herança normal.
  `x.f(args)` tenta primeiro os métodos do tipo e só usa a extensão quando nenhum serve aos argumentos (como em C#): vira a chamada
  estática de `f` com `x` como primeiro argumento (`TypeChecker.ExtensionWhenMembersFail`), e o receptor converte como um argumento.
  Ainda não: extensões com parâmetros de tipo próprios (LINQ) nem de receptor genérico, extensões declaradas em Tq, `ref this`, extensão
  de tipos sem lista de membros (inteiros, fatias). O dump do módulo marca `<extension>`.
- `destroy valor` (`DeleteStatementNode` → `IrDelete`): chama o destructor do valor, a única forma de ele rodar por enquanto. O tipo tem de ter
  `destructor` (ele mesmo ou herdado), ou ser um tipo .NET que implementa `IDisposable` (`Destructors.Has`); senão é erro de compilação. O backend emite
  `IDisposable.Dispose` (`constrained.` + `callvirt` no endereço do valor, que é destruído no lugar e não numa cópia; `callvirt` numa classe, ou `*Classe`).
  Depois do `destroy` a variável (local ou parâmetro) está morta: usá-la, ou dar `destroy` de novo, é erro de compilação (`LifetimeChecker`, depois de checar o corpo
  de cada função), até ela receber um valor novo (`x = ...`). A análise segue todos os caminhos: um `if` ou um `match` junta os estados dos ramos (morta em um só
  deles é "pode ter sido apagada", também erro), e um `while` repete até o estado parar de crescer (apagar no corpo sem atribuir de novo é erro no turno seguinte).
  Só variáveis são seguidas; campos e elementos não.
- Destruição automática (`TypeChecker.Destruction`, depois de checar cada função): uma variável de um tipo com destructor (struct, classe ou `IDisposable` do .NET)
  é destruída onde deixa de ser acessível: no fim do bloco (em ordem inversa de declaração), antes de um `return` (depois de calcular o valor) ou de um
  `break` que a deixa (`IrReturnStatement.Cleanup`, `IrBreak.Cleanup`, `IrDestroy`), e quando um valor novo toma o lugar do que ela tem (`IrAssign.DestroyOld`).
  O `try` que devolve o erro também destrói o que está vivo (`IrUnary.Cleanup`). As saídas da função (`return`, `throw`, `try`) não copiam a destruição: guardam o valor e
  pulam para um bloco de finalização compartilhado no fim da função (`BodyEmitter.EmitReturnThrough`/`EmitFinalization`): um bloco por variável (a mais interna viva no ponto de
  saída), que destrói e segue para o da variável de fora, e o mais externo vai para o `ret`. `break` de laço e `break <valor>` copiam só os escopos que cruzam.
  Um parâmetro por valor é cópia da função e é destruído por ela; um `*T` é do chamador e não. Cópias são do C#: `return local` destrói o local, e a cópia que o
  chamador recebe tem o seu destructor chamado depois. Para as variáveis que um `destroy` destrói o backend guarda uma flag de "viva" (`TqFunction.DeletedVariables`):
  o `destroy` a apaga e a destruição automática a respeita, então nada é destruído duas vezes. O valor de uma chamada que ninguém guarda (`f()` como statement,
  com `f` devolvendo um struct por valor com destructor) é destruído na hora. Ainda não: outros temporários (argumentos, `f().campo`) e blocos de `match`
  dentro de outra expressão (só `match` como statement, ou o valor de um statement, é seguido).
- `defer` e `errdefer` (`DeferStatementNode` → `IrDefer`): `defer <statement>` (em geral um bloco) roda quando o **bloco** onde foi escrito é deixado, em ordem inversa
  de registro e na mesma lista da destruição automática (uma variável com destructor é um `defer` implícito: `TypeChecker.Destruction`, `Owned`). `errdefer` só roda quando a
  função devolve um erro (`throw`, o erro que `try` devolve, ou `return` de um `!T` que tem erro; um erro pego por `catch` dentro da função não conta) e a função tem de
  devolver `!T`; `errdefer (e) <statement>` dá o nome `e` (um `error`) ao erro. O statement roda no fim, não onde está escrito: lê as variáveis como estão na saída. O valor de
  `return` já foi calculado antes dos defers, e eles não o mudam. Dentro de um `defer` não pode `return`, `throw`, `try`, nem `break` que saia dele. O `AssignmentChecker` e o
  `LifetimeChecker` seguem o corpo numa cópia do estado: o que ele atribui ou apaga não vale para o que vem depois. Saídas da função usam o bloco de finalização
  compartilhado (os `errdefer` olham a flag `_failing` que a saída liga); `break`, `break <valor>` e o fim do bloco copiam as ações dos escopos que deixam, sem os `errdefer`.
  Exceções do .NET não passam pelos defers.
- Campos e base: depois do corpo do destructor de um struct rodam os destructors dos campos que são structs **por valor** com destructor (o último declarado
  primeiro; `TqStruct.DestroyedFields`, achados por `Destructors.Analyze`) e então o da base (uma classe chama o `Dispose` da base; um struct por valor tem a base
  como o campo `__base`). Um struct com tais campos tem destructor mesmo sem declarar um (o backend gera o `Dispose`). Campos que são referências (classes) não são
  destruídos: o objeto pode ter outros donos. Um `return` dentro do corpo do destructor pula essa parte.
- Fatia para view do .NET: em argumentos de chamada (só aí) um `[]T` vira `Span(T)`, `ReadOnlySpan(T)`, `Memory(T)` ou
  `ReadOnlyMemory(T)` (`ConversionRules.ClassifyArgument`, custo 20; o `T` tem de ser o mesmo do elemento; `[N]T` não converte, é um
  buffer da pilha). No backend a fatia é um `Tq.Slice<T>`, que converte para `Span`, `ReadOnlySpan` e `ReadOnlyMemory` (e `Memory` só se a memória é gerenciada: numa fatia de memória bruta lança exceção). O caminho contrário, `Span(T)` ou `Memory(T)` do .NET onde se pede `[]T`, é implícito em qualquer lugar (`ClassifyViewAsSlice`; os `ReadOnly*` não, porque a fatia é gravável);
  o que o .NET escreve no `Span` aparece na fatia. `&array` continua sendo `[]T`, não `*T`. Em atribuição e declaração não vale.
- Strings em linhas consecutivas são uma string só (`StringExpressionNode.Following`, no parser): cada literal (também os interpolados)
  é uma linha, com `\n` entre duas e nenhum no fim. Precisa haver quebra de linha entre eles (`"a" "b"` na mesma linha não junta);
  comentários e linhas em branco no meio não interrompem; vírgula ou operador separam; vale em qualquer lugar onde há uma string.
- `UnsafePtr(T)` (`StdTypes.UnsafePtr`): o ponteiro não gerenciado, intrínseco. Os `T*` do .NET são importados como ele (`void*` é
  `UnsafePtr(Opaque)`, `T**` é `UnsafePtr(UnsafePtr(T))`); `ref`/`out`/`in` continuam `Ref(T)`. No backend é `T*` do IL. O único valor
  que o Tq escreve é `null` (o ponteiro 0, em qualquer posição de argumento, atribuição ou declaração); nenhum outro literal converte, e `Ref(T)`
  e fatias nunca convertem para ele nem ele para elas. Desreferenciar, indexar e converter serão funções intrínsecas, ainda não feitas.
- `opaque` (`StdTypes.Opaque`) só existe por referência: `*opaque` é o `object` do .NET (o `System.Object` de um parâmetro, retorno ou
  campo é importado como ele) e `UnsafePtr(opaque)` é o `void*`; são tipos diferentes, e a conversão explícita entre eles (por `GCHandle`) ainda não foi feita. `opaque` sem `*`
  (variável, parâmetro, `[]opaque`, `?opaque`) é erro de compilação. Toda referência vai para `*opaque` sem conversão (classe, `*S` de
  protocolo ou interface, `string`, `error`) e volta com `as`; um valor (`5`, uma struct por valor) não vai. O `Object` importado de
  `Dotnet.System` continua existindo para os membros estáticos (`Object.ReferenceEquals`). `anytype` não vira mais `object`: ele só
  vale em tempo de compilação (parâmetros de funções intrínsecas), e quem precisava de "qualquer fatia" escreve `func f(type T, []T x)`.
- ABI do alvo (`TargetAbi`, em `Tqc.IR/Targets`): o backend responde os tamanhos que a linguagem não escreve: bits do `byte`, de `int/uint` e de
  `iptr/uptr`, cada um como lista de candidatos (`CecilBackend.Abi`: `int` = {32}, `iptr` = {32, 64}). O CLI escolhe o backend pelo `target` do `[project]`
  (o que vem antes do primeiro `-`; backend desconhecido dá `TargetAbi.Unknown`, sem nenhuma relação) e entrega ao analisador (`SemanticAnalyser.TypeCheck`
  → `ImplicitConversions.Abi`). `int/uint` e `iN/uN` nunca convertem implicitamente, em nenhum sentido e em nenhum tamanho: a conversão é sempre explícita, com `as`
  (`signed as int`). A ABI fica disponível ao analisador (`ImplicitConversions.Abi`) para o que depender do tamanho de `int`, mas hoje nenhuma regra de conversão
  a usa.
- Decisão em tempo de compilação sobre os tamanhos que dependem do alvo (`TypeChecker.Targets.cs`, `IrSizeChoice`, `IrSizeChoiceStatement`, `TargetSizes`):
  quando o alvo dá mais de um tamanho candidato a `int/uint` ou a `iptr/uptr` (no .NET: `iptr` = {32, 64}), o analisador confere cada expressão (de uma
  instrução, condição de `if`/`while`, declaração e passo do `while`, valor de campo, parâmetro padrão e caso de enum) uma vez para cada combinação de
  candidatos, como se o alvo só tivesse aquela; um `return` é conferido inteiro, porque a conversão do valor faz parte dele. Se as versões saem iguais (mesma
  árvore e mesmos tipos) o resultado é a própria expressão; se diferem, vira um nó de escolha com uma versão por combinação (todas com o mesmo tipo; se os tipos
  diferem é erro). Um erro que todas as combinações dão é dado uma vez; um que só algumas dão diz a linha, os tamanhos e o motivo
  (`... (when 'iptr' has 32 bits)`). O que depende do tamanho de `iptr/uptr` hoje: um literal inteiro tem de caber em todos os tamanhos (`5000000000` em `iptr`
  é erro para 32 bits). O backend escolhe a versão cujos tamanhos são os do alvo (`TargetSizes.Matches`); um tamanho com mais de um candidato (o `iptr` do .NET) não
  casa com nenhuma versão, porque o backend ainda não decide isso (um binário que serve a vários tamanhos fica para depois). Com um só candidato para
  tudo nada disso acontece e a IR é a de sempre. Limites: um bloco nunca é repetido inteiro; o tipo inferido de um `let` local que difere entre tamanhos não é
  detectado; deslocamentos de `iptr/uptr` continuam sendo erro; o literal em `int/uint` ainda não é conferido contra o tamanho.
- `Std.Type.SizeOf(T)` e `Std.Type.BitSizeOf(T)` (`StdType`): funções intrínsecas que recebem um tipo e devolvem um `uint`, o tamanho dele em bytes e em bits. São
  `TqFunction` sem corpo (`type T` como parâmetro de tipo), no namespace primitivo `Std.Type`; o backend reconhece e emite o `sizeof` do IL, então quem responde é o
  runtime (e o `iptr` não é decidido na compilação). Aceita inteiros, floats, `bool` e `char`, structs por valor, classes e `*T` (`Ref`: o tamanho de um inteiro
  nativo, já que o IL não mede um ponteiro gerenciado), `UnsafePtr(T)` e o `T` de uma função genérica. Os bits são os bytes vezes `ByteBits` da ABI do backend.
- `Std.Memory.Unsafe` (`StdMemoryUnsafe`, `UnsafeOperation`): intrínsecas de memória sobre `UnsafePtr(T)` e `Ref(T)`, sem corpo; o Cecil emite o IL (`EmitUnsafe`).
  Nada é conferido em tempo de execução. `ptrFromInt(type T, iptr|uptr) UnsafePtr(T)`; `intFromPtr(UnsafePtr(Opaque) | Ref(qualquer coisa)) uptr` (um `UnsafePtr(T)` de
  outro `T` passa por `ptrCast`; `Ref(AnyType)` e `UnsafePtr(AnyType)` como parâmetro casam com qualquer `Ref`/`UnsafePtr`, `ConversionRules`);
  `sliceFromPtr(type T, UnsafePtr(T) | Ref(T), uptr) []T` (um `Slice<T>` de memória bruta, `Std.Memory.Unsafe` no `Tq.Runtime`: a memória não é do slice, `T` não pode ter
  referências, e o tamanho cabe em `int`; senão lança exceção); `ptrCast(type T, UnsafePtr(qualquer)) UnsafePtr(T)`; `ptrAdd(type T, UnsafePtr(T), iptr)` e
  `ptrDiff(type T, UnsafePtr(T), UnsafePtr(T)) iptr`, em elementos; `ptr == null` / `ptr != null` (o `null` de um `UnsafePtr` é o endereço 0); `refFromPtr` e `ptrFromRef` (um `Ref` é um ponteiro gerenciado: o GC pode movê-lo, o
  `ptrFromRef` só serve para o que não se move); `bitCast(type To, type From, From) To` (`Unsafe.BitCast`: lança exceção se não forem valores do mesmo tamanho);
  `alignOf(type T) uint` (o .NET não informa: é o deslocamento de um `T` depois de um byte num struct sequencial; um tipo com referências alinha como ponteiro).
- Operações bit a bit, só de inteiros (`TypeChecker.VisitBitwise`): `a ⋏ b` (e), `a ⋎ b` (ou), `a ⊕ b` (ou exclusivo), `~a` (não), `a << n` e `a >> n`
  (`>>` aritmético em inteiro com sinal, lógico sem sinal), `a <<% n` e `a >>% n` (a quantidade é tomada módulo o tamanho do tipo). Sem alternativas
  em ASCII e sem atribuição composta. Precedência como Rust e Zig, do mais forte: `* /`, `+ -`, deslocamentos, `⋏`, `⊕`, `⋎`, comparações.
  Os dois lados de `⋏ ⋎ ⊕` vão para o tipo comum; o resultado de um deslocamento é o tipo do lado esquerdo e a quantidade é qualquer inteiro de
  até 64 bits. Um literal sem tipo não dá o tipo: `5 ⋏ 3`, `5 << n` e `~5` são erro (`x ⋏ 5` vale: o literal toma o tipo de `x`). `<<` e `>>`
  exigem quantidade menor que o tamanho em bits: literal é checado na compilação, o resto na execução (`OverflowException`). Inteiros
  nativos (`iptr`/`uptr`) não têm deslocamento ainda. IR: `BinaryOperator.BitAnd/BitOr/BitXor/ShiftLeft/ShiftRight/ShiftLeftWrap/ShiftRightWrap`,
  `UnaryOperator.BitNot`; a declaração como operadores intrínsecos dos inteiros fica para o passo de operadores da migração.
- Delegates do .NET (`Action`, `EventHandler`, `Action(i32)`) são `DotnetDelegate`: classes (logo `*Action`) cuja assinatura é a
  do `Invoke`. Eventos (`DotnetEvent`, lidos de `definition.Events`; os acessores `add_X`/`remove_X` continuam métodos) não têm valor:
  `x.Evento += f` e `x.Evento -= f` viram a chamada de `add`/`remove` com `f` como delegate. Em uma variável, parâmetro ou campo de
  delegate, `d += f` é `Delegate.Combine` e `d -= f` é `Delegate.Remove` (`IrDelegateChain`). `f` é o nome de uma função estática
  (de namespace ou `@static`) cuja assinatura é igual à do `Invoke` (`IrFunctionDelegate`: `ldnull`, `ldftn`, `newobj`); a conversão
  também vale em declaração/atribuição (`let *Action a = f`). Reconhece-se `+=`/`-=` pela localização: o lowering dá ao `a + b` a do
  `a += b` inteiro. Delegates genéricos (`Action(i32)`, `Action(f64)`) valem igual: o `Invoke` é lido em termos de `T` e `BindingsOf` dá o `T` do tipo. Ainda não: eventos estáticos, métodos de instância, função como argumento de chamada.
- `!T` e `?T` valem como expressão: o parser e o lowering os tratam como os operadores unários `!` (não lógico) e `?`
  (`UnaryOperator.Nullable`). O ReferenceBinder, depois de resolver o operando, decide: se ele é um tipo, a expressão vira
  uma referência a `Failable(T)` / `Nullable(T)`; senão continua sendo o operador. `?x` com `x` valor é erro de operador.
- Numa função `!T`, `return` é checado contra `T` (e `return` sem valor vale em `!void`); chamar a função dá `Failable(T)`.
- `T` converte implicitamente para `?T` e para `!T` (declaração, atribuição, argumento, `return` de `?T`), inclusive depois
  de uma conversão do próprio valor: `let ?i64 x = 5`, `let ?i32 y = soma(1, 2)`. A conversão custa um passo a mais que a
  exata, então um overload de `T` ganha de um de `?T`. No .NET `?T` de valor é `Nullable<T>` (`newobj`), `?T` de referência
  é a própria referência, e `!T` é `Tq.Failable<T>` com o `Value` preenchido e sem erro.
- Uso de `!T`: `try x` dá o `T` de um `!T`, ou **devolve o erro da função** (que precisa retornar um `!U`; senão é erro de compilação). Vale em
  qualquer expressão `!T` (chamada, variável, campo) e no meio de uma expressão maior (o que já estava calculado é descartado).
  `x.ignored()` e o postfixo `x!` (que o parser baixa para o mesmo operador, `UnaryOperator.Ignored`) dão um `?T`, `null` se houve erro (`!void`
  não deixa nada). Nenhum é função: são intrinsics da IR (`UnaryOperator.Try/Ignored/Unwrap`) e o backend lê os campos de `Tq.Failable<T>`
  (`Error`, `Value`) direto.
- `x catch { ... }` e `x catch(err) { ... }` (`CatchExpressionNode` → `IrCatch`): dá o `T` de um `!T`; o bloco só roda se houve erro, e `err`
  (`error`) existe só dentro dele. `break valor` dá o valor do `catch` mais próximo e sai do bloco; `break` sem valor continua sendo o
  do laço, e `return` sai da função. Se o valor é usado, o fim do bloco não pode ser alcançável. Ele pode ser alcançado em `!void` e quando o
  `catch` é uma instrução inteira (ninguém usa o valor), a não ser que o `T` tenha destrutor. `catch` é postfixo, como `!`: `a + f() catch {...}`
  é `a + (f() catch {...})` e `try f() catch {...}` é `try (f() catch {...})`. `catch` não é palavra reservada e pode vir na linha seguinte.
  Só dentro de funções. Um `for` sobre um enumerador com `Dispose` dentro de um `catch` que está no meio de uma expressão ainda é erro (.NET).
- `x catch <expr>`: se `x` (um `!T`) deu erro, o valor é `<expr>` (só avaliada no erro; é o mesmo que `x catch { break <expr> }`, então não há `err`). `<expr>` vai
  até o fim de uma expressão sem atribuição (`f() catch 40 + 2`). `catch (e) {` com `{` depois dos parênteses é o nome do erro; `catch (e)` sem bloco, ou `catch (a + b)`,
  é a expressão entre parênteses.
- `return x`, com `x` do mesmo `!T` da função, devolve o `x` como está, com o erro se houver.
- **Ternário `c ? a : b`** (`TernaryExpressionNode` → `IrConditional`): `c` é `bool` e só o ramo escolhido roda. Fica abaixo de `..` e acima da
  atribuição. O ramo do meio é uma expressão inteira até o `:` (`a ? b ? c : d : e` é `a ? (b ? c : d) : e`; o `:` de um passo de range
  ali dentro não conta) e o `else` é outro ternário, associativo à direita (`a ? b : c ? d : e`). O `?` fica na linha onde a condição termina.
  O tipo é o que os dois ramos alcançam sem `as`: `T` e `?T` dão `?T`, `x ? 1 : y` toma o tipo de `y`, e `u8 n = c ? 1 : 2`
  dá o tipo pedido aos dois literais; sem tipo em comum é erro. O Cecil emite `brfalse`/`br` e os dois ramos deixam um valor do mesmo tipo.
- Uso de `?T`: `x == null` / `x != null` (só `?T`), `a ?? b` (`BinaryOperator.Coalesce`; `b` é convertido a `T` e só é avaliado se
  `a` é null), `x.unwrap()` e `x.value` (o `T`; null lança `InvalidOperationException`). `x.?` é açúcar sintático de `x.unwrap()`: é postfixo e
  encadeia (`a.?.b`, `a.?[0]`). Em `Nullable<T>` o backend usa
  `HasValue`/`get_Value`/`GetValueOrDefault`; um `?T` de referência é a própria referência.
- **`?T` como condição** (`TypeChecker.Narrowing.cs`): `if (x)` é verdadeiro quando `x` tem valor e `if (!x)` quando não tem; `while`, o `?:`,
  `!`, `and` e `or` também aceitam `?T` (o checker reescreve para `x != null`). Onde a condição garante o valor, uma variável local ou parâmetro
  `x` é lido como `x.?` e tem o tipo `T`: dentro do `if`, no lado direito de `and`/`or` (`!x or x > 10`), no ramo do `?:` e no corpo do `while`.
  Depois de um `if` cujo outro caminho não chega ao fim (`return`, `throw`, `break` ou chamada de função `noreturn`), vale pelo resto do bloco.
  Uma atribuição a `x` (ou `&x`, `x++`) encerra; num laço, o que é atribuído nele não vale no começo de cada volta; `match`, `catch`, `for` e
  `defer` não deixam o que sabem sair deles.
  **Caminhos de campos** (`manifest.project`, `a.b.c`): valem quando a raiz é uma variável local ou parâmetro e cada passo é uma struct **por valor**
  (um ponteiro, uma referência, um `@refonly` ou um slice no caminho cortam: outra coisa pode alcançar aquele lugar). Terminam com: atribuição ao caminho ou
  a uma parte dele (`manifest = ..`, `manifest.project = ..`); chamada, num lugar por valor do caminho, de um método que não é `@readonly` (os de
  leitura do .NET, como `get_X`, não contam; um método do mesmo módulo é avaliado na hora, pelo corpo já checado, estando declarado antes ou depois;
  só os que se chamam em ciclo (`a` chama `b` que chama `a`) contam como escrita naquele ponto); e, para
  sempre na função, `&` da raiz. Escrever num campo não relacionado não desfaz. Num laço vale o mesmo, de forma mais grossa: o que é escrito no laço
  (e o pai do alvo, que pode ser uma propriedade) não vale no começo de cada volta.
- **Erros** (`error`, `Std.Types.Error`, um primitivo): a base de todo erro. É escrito **como um valor, sem `*`** (como `string`), mas por dentro
  é sempre uma referência: copiar, passar e guardar um `error` aponta para o mesmo objeto. Um erro é uma struct que estende `error`, direta ou
  indiretamente (`struct NaoAchou extends error { ... }`), e `new NaoAchou()` dá um `NaoAchou`. Vai para um `error` sem conversão e volta com
  `as`; `?error` é o que pode ser nulo. `*error` e `*NaoAchou` são erro de compilação, e `&` de um erro também. `new error()` é erro: só o
  que o estende é criado. No .NET é a classe abstrata `Tq.Error` do `Tq.Runtime`, e o campo `Error` do `Tq.Failable<T>` é desse tipo.
- `throw valor` devolve o erro da função, que precisa retornar um `!T` (senão é erro de compilação); `valor` é um `error` ou um `X` que
  estende `error` (um `?X` precisa de `.?`). Como o `return`, destrói o que sai de escopo. Na IR é um `IrReturnStatement` com `Throws`.
  `throw err` dentro de um `catch(err)` relança; `case NaoAchou e` num `match err` diz qual erro é. Um erro que sai de um `main` `!void` é
  ignorado.
- **Ternário `c ? a : b`** (`TernaryExpressionNode` → `IrConditional`): `c` é `bool` e só o ramo escolhido roda. Fica abaixo de `..` e acima da
  atribuição. O ramo do meio é uma expressão inteira até o `:` (`a ? b ? c : d : e` é `a ? (b ? c : d) : e`; o `:` de um passo de range
  ali dentro não conta) e o `else` é outro ternário, associativo à direita (`a ? b : c ? d : e`). O `?` fica na linha onde a condição termina.
  O tipo é o que os dois ramos alcançam sem `as`: `T` e `?T` dão `?T`, `x ? 1 : y` toma o tipo de `y`, e `u8 n = c ? 1 : 2`
  dá o tipo pedido aos dois literais; sem tipo em comum é erro. O Cecil emite `brfalse`/`br` e os dois ramos deixam um valor do mesmo tipo.
- Uso de `?T`: `x == null` / `x != null` (só `?T`), `a ?? b` (`BinaryOperator.Coalesce`; `b` é convertido a `T` e só é avaliado se
  `a` é null), `x.unwrap()` e `x.value` (o `T`; null lança `InvalidOperationException`). `x.?` é açúcar sintático de `x.unwrap()`: é postfixo e
  encadeia (`a.?.b`, `a.?[0]`). Em `Nullable<T>` o backend usa
  `HasValue`/`get_Value`/`GetValueOrDefault`; um `?T` de referência é a própria referência.
- Ainda não existe criar um erro (nada lança/retorna um `Error` ainda; `Error` é `object`). Os testes forjam um com `Unsafe.bitCast` de um struct
  com o mesmo layout (`Resources/Tests/Builtins/failables.tq`).

## Cache (`.tq-cache`)

O compilador e o language server guardam o que pode ser reaproveitado em `.tq-cache`, ao lado do arquivo de build (e da pasta `.tq-out`);
a pasta pode ser apagada a qualquer momento e entra no `.gitignore`.

- `.tq-cache/inc`: o cache da compilação. Por enquanto, os módulos `dotnet` já analisados (`inc/dotnet/<Módulo>.<hash>.tqc`): ler
  os metadados de uma biblioteca grande e montar o grafo de tipos é o que mais demora, então o grafo é gravado em binário e lido de volta nas
  próximas compilações (e pelo language server, que lê e grava a mesma pasta). As referências do Cecil são gravadas pela estrutura
  (tipo, escopo, assinatura) e resolvidas sob demanda: os assemblies só são abertos quando o backend precisa deles.
- A chave de cada entrada é o nome do módulo, a versão do formato, a versão do próprio compilador e, para cada assembly, nome, versão,
  caminho, tamanho e data de modificação. Mudou qualquer um, a entrada antiga é ignorada e uma nova é gravada. Arquivo ilegível, de outro formato
  ou pasta sem permissão de escrita nunca param a compilação: o módulo é só analisado de novo.
- `.tq-cache/debug`: os dumps de `--dump-ir`.

## Dump da IR (`--dump-ir`)

`tqc build_toml [build.toml] --dump-ir` escreve a IR de cada módulo Tq em `.tq-cache/debug/<Módulo>.tqir` (ao lado do arquivo de build),
depois da checagem de tipos e mesmo quando há erros (`SemanticAnalyser.DumpIr` / `IrDumper`). A sintaxe lembra a LLVM IR: o tipo vem
antes do valor e toda operação é uma chamada. O controle de fluxo continua estruturado (`if`, `while`, `match`), porque a IR é uma árvore.

```
namespace Std.Console {
    %Std.Console.Health = public type class extends %Base {    ; ns=Game · /caminho/health.tq(3,1)
        field public i32 @Std.Console.Health.value    ; ns=Game · /caminho/health.tq(4,5)
        define public void @Std.Console.Health.change(i32 %new) {    ; ns=Game · /caminho/health.tq(6,5)
            i32 store(i32 field(Health %this, @value), i32 add(i32 %new, i32 1))    ; @7:9
            void call @Console.Write(string %s)    ; @8:9
            ret void    ; @9:9
        }
    }
}
```

- **Toda** expressão é `tipo operação(argumentos)`. O tipo é o do type checker, escrito como nas mensagens de erro (`i32`, `ref Foo`,
  `!i32`, `?T`, `[]string`); `?` se não tem tipo. Uma constante é `tipo valor` (`i32 5`, `bool true`, `string "texto"`).
- Nomes: `%x` é local, parâmetro ou `this`; `@x` é função, campo, propriedade ou namespace; `%X` é um tipo.
- Operações: `call`, `new`, `convert`, `store`, `field`, `prop`, `member`, `index`, `array`, `range`, `addr`, `is`/`is.exact`, `match`,
  `concat`, `local` (declaração de variável) e uma por operador: `add`, `add.wrap`, `add.sat`, `sub*`, `mul*`, `div`, `div.floor`,
  `div.ceil`, `rem`, `pow`, `pow.wrap`, `pow.sat`, `eq`, `eq.exact`, `ne`, `lt`, `gt`, `le`, `ge`, `coalesce`, `not`, `neg`, `inc`,
  `inc.post`, `dec`, `dec.post`, `try`, `ignored`, `unwrap`, `nullable`.
- Uma chamada diz a função que o checker escolheu (`call @Console.Write(...)`); se ainda é um grupo de sobrecargas:
  `call UNRESOLVED @Write(...)`. Um `new` sem construtor resolvido é `new UNRESOLVED %Tipo(...)`.
- Um nome que o binder não conseguiu ligar sai como `?nome`; atributos saem como `!nome(args)` (`UNKNOWN attribute` no comentário
  para os que não existem).
- Comentários começam com `;`. Cada instrução termina em `; @linha:coluna`; membros trazem acesso (`public`, `private`...), o
  namespace (`ns=`), `allow=`/`deny=` e a posição `arquivo(linha,coluna)`. Propriedades mostram `getter/setter`, `accessors resolved`,
  `uses field`; funções mostram `owner=`, `overridable`; structs mostram `class`, `abstract`, `final`.
- Imports e declarações por arquivo, `extends`/`implements`, construtores, `typedef`s (tipo base, casos) e propriedades
  (`get`/`set`, o que o checker resolveu, `backing field`) também saem.

## `<inteiro>.min` e `<inteiro>.max`

`u8.max`, `i32.min`, `i128.max`... são os limites dos tipos inteiros (`int`/`uint` têm 32 bits). São constantes **com o tipo** (`u8.max` é
um `u8`, não um literal sem tamanho), então `Test.assert(u8.max, 255)` escolhe a sobrecarga de `u8` e `u8.max + 1` estoura em `u8`. Em
`iptr`/`uptr` os limites dependem da plataforma, e pedi-los é erro. Duas constantes literais continuam dobrando em uma só
(`2 ** 8 - 1`); uma constante com tipo, não.

## `null`

`null` é um literal de tipo `null`, que só se converte para um `?T` (parâmetro, atribuição, retorno, campo: `let ?i32 x = null`).
Para `T` de referência (`?string`) sai `ldnull`; para `T` de valor, `?T` é `System.Nullable<T>` e `null` é o valor vazio
(`initobj`). `let x = null` é erro (não há tipo a inferir), e `null` onde não cabe diz que só um tipo `?T` pode ser `null`.
`x == null`, `??` e `.unwrap()` estão na seção de `Ref`/`Failable`/`Nullable`.

## Operadores de inteiros em .NET

| Operador | Significado | Como sai em .NET |
|---|---|---|
| `+ - *` | checados (lançam `OverflowException`) | `add.ovf`, `sub.ovf`, `mul.ovf` |
| `+% -% *%` | dão a volta (wrap) | `add`, `sub`, `mul` + corte para o tamanho |
| `+\| -\| *\|` | saturados nos limites do tipo | `Tq.Ops.AddOnBounds<byte>(a, b)` etc. |
| `/` `%` | divisão truncada, resto | `div`, `rem` |
| `/_` `/^` | divisão para baixo / para cima | `Tq.Ops.DivFloor<int>(a, b)` |
| `**` | potência, checada (floats: `Math.Pow`) | `Tq.Ops.Pow<byte>(a, b)` |
| `**%` `**\|` | potência com wrap / saturada | `Tq.Ops.PowWrap<T>` e `PowOnBounds<T>` |

O `Tq.Runtime.dll` é escrito em C#, no projeto `Src/Tqc.Backend.Cecil.Runtime` (`Tq.Failable`, `Tq.TqFormatter`, `Tq.Ops`, `Slice<T>` e a
parte da std que depende de C#: `Std.Io`, `Std.Console`, `Std.Fs`, `Std.Memory`...). O namespace do Tq vem do namespace do C# (`Tq.Std.Memory` é `Std.Memory`). As funções e campos de um namespace ficam numa classe estática marcada com `[TqNamespace]` sem nome; `[TqNamespace("Path")]` cria um sub-namespace. Os tipos levam atributos `Tq*` (`TqRole`, `TqNamespace`,
`TqErase`, `TqAbstract`...) que só existem para o C#: para o compilador, tudo continua sendo membro .NET. Um pré-processador
(`RuntimeProcessor`, em `Tqc.Dotnet`) lê a dll, apaga o que é só andaime, resolve nomes e papéis e guarda o resultado num cache
(`.tq-cache/inc/runtime`); só membros com atributo são visíveis ao Tq, e eles são mesclados na `Std` pelas regras de `@linkage`.

**`int`/`i32` e `uint`/`u32` em C#:** `System.Int32` e `System.UInt32` chegam ao Tq como os naturais `int` e `uint`. Para dizer que um parâmetro, retorno,
campo ou propriedade é de tamanho fixo, use `[TqType(TqTypeKind.I32)]` ou `[TqType(TqTypeKind.U32)]` (`Attributes.members.cs`). Só o *leitor* usa o atributo:
nenhum módulo .NET que o Tq gera o carrega. Nos tipos do `Tq.Runtime` o `RuntimeProcessor` apaga o atributo, então ele o guarda antes no
`RuntimeManifest.Sized` (chave `Metodo#0` para o parâmetro, `Metodo#return` para o retorno, ou o nome do campo/propriedade); numa dll de terceiros o leitor lê
o atributo direto. Aplicado a um tipo que não é `Int32`/`UInt32`, o atributo é ignorado em silêncio. O `TextWriter.write(int)` e `write(uint)` agora são
`i32` e `u32`, e `Console.write(int)` (natural) chama `write(value as i32)`.

Os operadores sem instrução são métodos genéricos de `Tq.Ops` (generic math, `IBinaryInteger<T>`), escritos em C#. O backend só
emite `a`, `b` e um `call` para `Name<T>`. A potência é por quadrados sucessivos (sem alocação e exata: `Math.Pow` é `double`, só
tem 53 bits). Floats têm `**`, `/_` e `/^` (`Math.Pow`, `Math.Floor`, `Math.Ceiling`); saturar ou dar a volta num float é erro.

**Constantes:** os inteiros de compile time são `System.Numerics.BigInteger` (antes `decimal`, limite de ~7,9e28). Duas constantes
numéricas viram uma constante só no type checker (`2 ** 128 - 1`, `-(2 ** 127)`), sem tamanho, então não estouram: só precisam
caber no tipo que as recebe. `+% +| ...` entre constantes é a operação comum (não há tamanho para dar a volta).

Os módulos que não são Tq também saem, na mesma pasta (`SemanticAnalyser.DumpMembers` / `ModuleDumper`), com os
membros como o type checker os enxerga, para comparar com uma chamada que "could not be resolved":

- `Std.compiler.tqir`: o que o compilador cria para o `Std` (os structs primitivos com seus parâmetros e o
  `Std.Math.Operator` com os casos).
- `<Módulo>.dotnet.tqir`: cada módulo `dotnet`, com namespaces, `class`/`struct`/`enum`/`interface` (e `extends`),
  métodos (`func nome(p: tipo) -> retorno <static virtual abstract>`, construtores, propriedades, campos e constantes).
  Cada tipo e método traz o nome .NET em comentário (`// [System.Runtime]System.Console::WriteLine`). Um tipo que o
  tradutor ainda não suporta aparece como `UNSUPPORTED(nome)`, e é ele que deixa uma sobrecarga sem resolver.
  Só os membros próprios de cada tipo são listados, não os herdados.

## Backend .NET (`Tqc.Backend.Cecil`)

Com `target = "dotnet"` em `[project]` do `build.toml`, depois de checar todos os módulos sem erros o compilador emite um
assembly por módulo Tq (`<Módulo>.dll`) em `out-dir` (padrão `.tq-out`), com Mono.Cecil. O módulo raiz (`root`) vira um
programa: `main()` ou `main([]string args)` é chamado por `EntryPoint.Main(string[])` (classe própria no topo), e ele ganha um
`<Módulo>.runtimeconfig.json` para rodar com `dotnet <Módulo>.dll`. Os módulos saem em ordem de dependência, e um
assembly referencia os definidos antes dele.

**Herança de struct por valor** (`struct FileReader extends Reader`, nenhuma das duas `@refonly`): .NET não tem herança de
value type, então ela é montada com o que existe. A struct que estende guarda a base num campo `__base`; por valor, o código
percorre o caminho (`d.__base.x`). Cada struct da hierarquia (as que estendem ou são estendidas por outra do mesmo módulo):

- `*S` é uma **referência de verdade**, para um objeto da classe aninhada `S.Ref`. As classes se estendem como as structs
  (`D.Ref` estende `B.Ref`), então `*D` serve onde se espera `*B` sem conversão, e `x as *D` é um `castclass`. Uma referência pode ser
  campo, ser retornada e guardada. Quem guarda a struct é `S.Box`, a classe concreta (um campo `__value`).
- `S.Ref` tem a propriedade `ref S Value` (abstrata; o `Box` implementa), por onde os campos são lidos e escritos sem cópia; o `Value` da
  classe de cima é sobrescrito pela propriedade `@base_N` (N = profundidade daquela struct, a raiz é 0), que dá o `__base`. E tem um método virtual por função da struct, que chama a função no valor; o `@override` de
  uma struct sobrescreve o método da classe de cima, então a chamada por referência chega na função mais derivada, com o despacho
  virtual do próprio .NET.
- Um valor (`S`) passado onde se espera `*S` vira um novo `Box` com uma cópia dele: a alocação é a criação da referência.

Limites: a base precisa ser do mesmo módulo; `this` dentro de uma função da struct é o valor (`ref S`), então chamar uma função virtual
por `this`, ou por um valor, chama a função daquela struct (sem despacho); funções genéricas não ficam na classe `Ref`; ainda não
existe `is`.

**Membros herdados de tipos .NET:** classes herdam de `System.Object` (`ToString`, `Equals`, `GetHashCode`) e de toda a
cadeia, inclusive de bases fora dos assemblies do módulo (seus membros também são lidos); structs e enums enxergam os de
`Object`, interfaces os das interfaces que estendem e os de `Object`. As sobrecargas da classe se juntam às herdadas
(a da base com os mesmos parâmetros some), construtores não são herdados, e um valor que chama algo de `Object` é boxado.

**Funções genéricas** (`func copy(type T, []T a, []T b)`): os parâmetros do tipo `type` vêm primeiro na chamada
(`copy(i8, a, b)`), valem como `T` no resto da assinatura (o type checker troca `T` pelo tipo dado em cada chamada, também
no tipo de retorno) e viram **parâmetros genéricos do método .NET**; o `type` nunca vai para o runtime, e as chamadas
instanciam o método com os tipos dados. `anytype` vira `Object`. Dentro do corpo, `T == T` compara como objeto e `x as string`
usa `Convert.ToString`.

**Os corpos são traduzidos para IL** (`BodyEmitter`): `return`, `if/elif/else`, `while` (com declaração e passo),
`break`, variáveis locais, atribuições (a variáveis, parâmetros, campos, propriedades .NET e elementos de slice),
chamadas (Tq e .NET, com valores padrão de parâmetros), `new`, conversões numéricas, strings (`+`, comparações,
interpolação `"a \{expr} b"`), `[a, b]`, `++`/`--`, `!`, `-`. Literais assumem o tipo esperado; `a + b` é checado (lança no overflow) e
`+%`/`-%`/`*%` dão a volta. `return v` em função `!T` embrulha em `Tq.Failable<T>` sem erro. O que ainda não existe
(`+|` e afins `OnBounds`, `DivFloor`/`DivCeil`, `?` nullable, propagação de falha, `lazy`, índice múltiplo) é
**reportado como erro do backend**, nunca ignorado em silêncio. Propriedades automáticas e construtores padrão são reais;
uma função sem corpo (`@abstract`) continua lançando `NotImplementedException`. `System.Runtime` (de onde vêm `Object`, `Int32` etc.) é implícito: é
usado com ou sem um módulo `dotnet` que o liste.

- Um namespace que tem membros vira uma classe estática: suas funções e campos são membros estáticos dela, seus
  structs e typedefs são tipos aninhados, e os namespaces filhos são classes estáticas aninhadas (`Std/Console/Foo`).
  Um namespace sem membros próprios no topo é só um namespace .NET no nome do que contém.
- `struct` é um value type, ou uma classe com `@refonly` (ou que estende uma classe, Tq ou .NET); `@abstract`, `@final` e `protocol` viram os flags .NET.
  `extends` de um protocol é `implements`, o resto é a classe base. `typedef` é um enum (os casos nomeados são
  as constantes; casos numéricos sem nome não aparecem; o valor de um caso é um número ou uma constante .NET, como `CsSeekOrigin.Begin`). Structs genéricas: ver "Structs genéricas de Tq em .NET".
- Acesso: `@public` é público; o resto (namespace/módulo) é `internal`, o máximo que o .NET diz.
- Funções: `@static`, `@virtual` e `@override` viram os flags; `lazy` ainda não.
  Classes sem construtor ganham o construtor sem argumentos; o `destructor` é o `Dispose` do `IDisposable`, que o tipo (struct ou classe) implementa, e não um finalizador: só roda com `destroy`. Uma classe que estende outra com destructor sobrescreve o `Dispose` dela (o destructor da base é chamado depois, ver abaixo).
- Propriedades são propriedades .NET; o campo de apoio (`<nome>k__BackingField`) é criado pelo backend quando
  `HasBackingField`. `get = f` precisa nomear uma função do mesmo tipo.
- Tipos: `i8`..`i128`/`u8`..`u128`, `int`/`uint` = 32 bits, `iptr`/`uptr` = `IntPtr`/`UIntPtr`, `f16/f32/f64`
  (`Half/Single/Double`), `bool`, `char`, `string`, `[]T` = `T[]`, `const T` = `T` (uma constante com valor literal é
  um campo `literal`). `*T` de uma classe é a própria classe e de um valor é `T&` (só em parâmetros e retornos).
  `?T` é `Nullable<T>` para valores e `T` para referências. `!T` é `Tq.Failable<T>` e `!void` é `Tq.Failable`, structs
  de um assembly `Tq.Runtime.dll` (campos `Value` e `Error`; `Error` é `object` até existir `Std.Types.Error`).
- Ainda sem: valor inicial de campos (precisa de construtor), `@packed`/`@union`/layout, `f80`/`f128`/`i256`,
  funções ou campos dentro de `typedef`, `for`/`continue`.

**Tipos genéricos do .NET (etapa 1a):** o nome de um tipo genérico não leva a aridade, então `Span<T>` é `Span` e
`from Dotnet.System import { Span }` funciona. Se um nome tem várias aridades (`Action`, `Action<T>`...), a de menos
parâmetros fica com o nome e as outras viram `` Nome`N `` (N = número de parâmetros). Usar o tipo ainda dá erro claro
no backend ("The generic type 'Span' of .NET..."): instanciar com `Span(i8)` é a etapa 1b.

**Métodos .NET que o Tq não consegue chamar:** um método (ou construtor) com um parâmetro de tipo sem equivalente em Tq
(`char[]`, `Span<T>`, genéricos...) não é candidato a sobrecarga. Antes o parâmetro desconhecido aceitava qualquer
argumento e a chamada ficava sem decidir em silêncio (`Console.Write(string)` competia com `Write(char[])`).

**`len` de slices e arrays:** `slice.len` (e `array.len`) é um `int` (o mesmo tipo de `let i = 0`, então `i < slice.len` não pede `as`); não dá para
atribuir. No .NET é `ldlen` + `conv.i4` num array e o campo `Length` do `Slice<T>` num slice.

**Métodos genéricos e arrays do .NET (etapa 1b, parte 1):** os parâmetros genéricos de um método .NET são os primeiros
argumentos da chamada, como numa função genérica de Tq: `GC.AllocateArray(T, length as int, false)` chama
`GC.AllocateArray<T>(int, bool)` (`DotnetMethod.TypeParameters`; no dump aparece `func AllocateArray(type T, ...)`). O checker troca
o `T` pelo tipo dado no retorno e nos parâmetros, e o backend monta um `GenericInstanceMethod`. Não há inferência: o tipo
é sempre escrito. Um array `T[]` do .NET é um slice `[]T` de Tq (só de uma dimensão), então os métodos com `char[]`, `byte[]` etc. voltam a ser
chamáveis; `char` do .NET sai como `System.Char`. Tipos genéricos (`Span<T>`, `List<T>`) ainda não: parte 2.

**Tipos genéricos do .NET (etapa 1b, parte 2):** um tipo genérico (`List<T>`, `Span<T>`, `Dictionary<K, V>`) é um construtor de
tipos e se usa como uma struct genérica de Tq: `List(i8)`, `Dictionary(string, i32)`. Classes, structs e interfaces (`IEnumerable(i32)`; delegates
genéricos ainda não). Uma classe vai onde uma interface que ela implementa é esperada, também genérica: `List(i32)` vai onde `IEnumerable(i32)` é
esperado (`DotnetClass.Implements`, com os `T` do tipo trocados pelos argumentos). Membros herdados de interfaces-pai genéricas ainda não
substituem os `T`. Os argumentos são tipos explícitos, sem inferência, e `new List(i8)()` usa os construtores de `List`.
- Os `T` do tipo são parâmetros do tipo `type` (`DotnetClass.Parameters`, no dump `class List(T)`). Os membros do tipo usam esses `T`,
  e o checker os troca pelos argumentos do valor em que o membro é usado: o campo, a propriedade, o indexador e o retorno de
  `list.add(x)` de um `List(i8)` saem em termos de `i8`, e `x` é verificado como `i8`.
- Um tipo genérico de .NET que aparece na assinatura de um membro (`IEnumerable<T>` não, mas `List<T>` e `Span<byte>` sim) vira essa aplicação,
  então esses membros passam a poder ser chamados.
- No backend vira um `GenericInstanceType`, e os métodos, campos, propriedades e construtores são referenciados através dele.
  Chamar métodos estáticos através de um tipo genérico (`List(i8).Foo()`) ainda não.

**Potência `**`:** `a ** b` tem precedência acima de `*` e associa à direita (`2 ** 3 ** 2` é `2 ** 9`); o operando é um prefixo, então
`-2 ** 2` é `(-2) ** 2` (use `-(2 ** 2)`). O lexer não distingue `**` de `**T` (referência a referência), então são duas estrelas coladas e
quem decide é o parser: depois de um operando é potência. `a * *b` (com espaço) continua sendo `a * (*b)`. Por enquanto só em tempo de compilação
(os dois lados constantes): o expoente inteiro não pode ser negativo e o resultado precisa caber no `decimal` dos números de compilação
(~7,9e28, ou seja, `2 ** 96` passa e `2 ** 97` dá erro), o que ainda não cobre os limites de `i128`/`u128`.

## Structs genéricas de Tq em .NET

`struct DynamicArray(type T) { ... }` vira um tipo .NET com o parâmetro genérico `T` (os parâmetros do tipo `type` da struct, na ordem).
Outro tipo de parâmetro numa struct genérica dá erro. `DynamicArray(u32)` é o `GenericInstanceType` com `uint`, e `T` dentro dos membros é o
parâmetro do tipo. Campos, funções e construtores são referenciados através do tipo instanciado: o de fora (`DynamicArray<uint>`) ou, dentro da
própria struct, ela com os seus parâmetros (`DynamicArray<!0>`). Funções `@static` de struct genérica ainda não.

**Valores iniciais de campos** (`let _list = new List(T)()`): são código, então entram no início de cada construtor, na ordem em que foram
escritos, antes do corpo. Uma classe sem construtor declarado já tinha o construtor sem argumentos; agora uma struct por valor sem construtor
declarado, mas com valores iniciais, também ganha um (`new X()` chama ele). Sem valores iniciais, `new X()` continua sendo tudo zero
(`initobj`), e `default`/arrays de structs não passam por construtor (regra do .NET). Campos estáticos com valor inicial ainda não.

**Indexadores em .NET:** as funções `@indexerGet` e `@indexerSet` de uma struct viram os acessores `get_Item`/`set_Item` de propriedades
`Item` (o que uma linguagem .NET enxerga como `a[i]`); um `@indexerSet` casa com o `@indexerGet` de mesmos índices, e a struct ganha
`DefaultMember("Item")`. Os indexadores podem ser `@private`: servem a `a[i]` de qualquer lugar, e no .NET os acessores são públicos.

**Funções sem corpo:** uma função pode terminar na assinatura, sem `{ }` (`@public func write(string value)`, com ou sem tipo de retorno),
até o fim da linha, do arquivo ou da struct. Numa struct `@abstract` ou num protocol é uma função abstrata; em qualquer outro lugar ela
continua sem corpo e o backend .NET emite um stub que falha ao ser chamado.
