# Spike do backend Rust (fase 0)

Rust escrito à mão para o que o backend deve gerar, e como o `rustc` reage aos bugs de memória do Tq. `./run.sh` compila cada caso e confere o cabeçalho (`// out:` ou `// expect: E0xxx`). Resultado: 21 de 21.

- `ok/` (12 casos que compilam e imprimem o esperado): inteiros, struct `Copy`, `Drop` e ordem de destruição, `∅` como `let x: T;`, array de `Option`, slices, `&mut`, `Result`/`?`, `Option`, `defer` por guarda, `Box`, `dyn Trait`.
- `err/` (9 casos que o `rustc` recusa com o código esperado):
  - Achados que o oráculo repete do compilador Tq: alias depois de `destroy` (E0505), slice de local devolvido (E0515), `&x` devolvido (E0515), destruir duas vezes (E0382), `∅` sem valor em um ramo (E0381).
  - Bugs que o Tq **ainda não** pega e o `rustc` pega: devolver parâmetro por valor (E0507, F2), devolver campo por valor (E0507, F2), dar valor próprio a um nome que é cópia (E0308, D4).
  - Ruído esperado: dois `*S` mutáveis do mesmo valor (E0499) é legal no Tq e precisa de triagem.

Diferenças que o spike já mostrou:
1. O fim de um array `[Option<T>; N]` destrói do primeiro ao último; o Tq destrói do último ao primeiro. O backend precisa soltar os elementos explicitamente de trás para frente.
2. O temporário de `take(&Tally{..})` morre no fim da instrução (igual ao Tq), mas a variável `_b` só morre no fim do bloco: o teste precisa de um escopo próprio.
3. A atribuição de `∅` vira erro estático no Rust (E0381): o bit em tempo de execução do Tq só é necessário onde o Rust recusa.
