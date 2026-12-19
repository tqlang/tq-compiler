#!/bin/bash
# Compiles every case with rustc and checks it against the header: `// out:` (the standard output) or `// expect: E0xxx`.
# Usage: ./run.sh            (from this directory; needs rustc)
cd "$(dirname "$0")"
tmp=$(mktemp -d)
failed=0
for file in ok/*.rs err/*.rs; do
    name=$(basename "$file" .rs)
    expected_out=$(grep -m1 '^// out:' "$file" | sed 's|^// out: *||; s|   (.*||')
    expected_err=$(grep -m1 '^// expect:' "$file" | sed 's|^// expect: *||')
    if rustc --edition 2024 --crate-name "$name" -A warnings -o "$tmp/$name" "$file" 2> "$tmp/$name.err"; then
        if [ -n "$expected_err" ]; then echo "FAIL $file: compiled, but $expected_err was expected"; failed=1; continue; fi
        actual=$("$tmp/$name" | tr '\n' ' ' | sed 's/ *$//')
        if [ "$actual" == "$expected_out" ]; then echo "ok   $file"; else echo "FAIL $file: got '$actual', expected '$expected_out'"; failed=1; fi
    else
        if [ -z "$expected_err" ]; then echo "FAIL $file: does not compile"; head -5 "$tmp/$name.err"; failed=1; continue; fi
        if grep -q "error\[$expected_err\]" "$tmp/$name.err"; then echo "ok   $file ($expected_err)"; else echo "FAIL $file: another error than $expected_err"; grep -m3 "^error" "$tmp/$name.err"; failed=1; fi
    fi
done
rm -rf "$tmp"
exit $failed
