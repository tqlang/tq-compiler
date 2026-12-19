// Tq (a runtime exception at the end of the function today): func f(bool c) i32 { let i32 x = ∅; if (c) x = 3; return x }
// expect: E0381
// Rust finds it at compile time: a static error where the Tq bit mask throws at run time.
fn f(c: bool) -> i32 {
    let x: i32;
    if c { x = 3 }
    x
}

fn main() {
    println!("{}", f(true));
}
