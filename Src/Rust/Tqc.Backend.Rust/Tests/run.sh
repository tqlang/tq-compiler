#!/bin/bash
# Builds every case of `cases/` with the Rust target and checks the header (the lines `# ...` at the start):
#   # exit: N            the program must end with the exit code N (the `main` gives an integer)
#   # error: TEXT LINE   the build must fail with an error of rustc that has TEXT (a code such as E0381, or words of the message), at the line LINE of the Tq
# Usage: ./run.sh [path of Tqc.CLI.dll]       (needs dotnet and rustc)
cd "$(dirname "$0")"
cli=$(realpath "${1:-../../../Tqc.CLI/bin/Debug/net10.0/Tqc.CLI.dll}")
work=$(mktemp -d)
failed=0
for file in cases/*.tq; do
    name=$(basename "$file" .tq)
    dir="$work/$name"
    mkdir -p "$dir/Main"
    cp "$file" "$dir/Main/main.tq"
    cat > "$dir/b.toml" <<EOF
out-dir = ".tq-out"
cache-dir = ".tq-cache"

[project]
    name = "$name"
    target = "rust"
    root = "Main"

[[module]]
    name = "Main"
    path = "./Main"
    dependencies = []
EOF
    expected_exit=$(grep -m1 '^# exit:' "$file" | sed 's/^# exit: *//')
    expected_error=$(grep -m1 '^# error:' "$file" | sed 's/^# error: *//')
    output=$(cd "$dir" && dotnet "$cli" build_toml b.toml 2>&1)
    status=$?
    if [ -n "$expected_error" ]; then
        text=${expected_error% *}; line=${expected_error##* }
        if [ $status -ne 0 ] && echo "$output" | grep -q "rustc.*$text" && echo "$output" | grep -q "main.tq($line:"; then echo "ok   $file ($text at $line)"
        else echo "FAIL $file: expected \"$text\" at line $line"; echo "$output" | tail -6; failed=1; fi
    else
        if [ $status -ne 0 ]; then echo "FAIL $file: does not build"; echo "$output" | tail -8; failed=1; continue; fi
        (cd "$dir/.tq-out" && ./main); actual=$?
        if [ "$actual" == "$expected_exit" ]; then echo "ok   $file (exit $actual)"; else echo "FAIL $file: exit $actual, expected $expected_exit"; failed=1; fi
    fi
done
rm -rf "$work"
exit $failed
