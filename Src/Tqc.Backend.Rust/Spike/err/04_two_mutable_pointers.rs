// Tq (legal): let *S p = &x; let *S q = &x; p.v = 1; q.v = 2
// expect: E0499
// This is the noise of the oracle: Tq allows two live `*S` to the same value, Rust does not. It must be classified, not fixed.
struct S { v: i32 }

fn main() {
    let mut x = S { v: 0 };
    let p = &mut x;
    let q = &mut x;
    p.v = 1;
    q.v = 2;
}
