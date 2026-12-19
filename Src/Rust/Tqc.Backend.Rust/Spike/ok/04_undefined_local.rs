// Tq:
//   func f(bool c) i32 { let i32 x = ∅; if (c) x = 3 else x = 4; return x }
// out: 3 4
// Mapping: `= ∅` is a deferred initialization: `let x: i32;`. Rust proves the assignment statically (E0381 if it cannot); Tq's runtime bit
// is only needed where Rust would reject.
fn f(c: bool) -> i32 {
    let x: i32;
    if c { x = 3 } else { x = 4 }
    x
}

fn main() {
    println!("{} {}", f(true), f(false));
}
