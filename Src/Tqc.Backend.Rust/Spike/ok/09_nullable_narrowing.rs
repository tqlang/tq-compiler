// Tq:
//   func f(?i32 v) i32 { if (v != null) return v + 1; return 0 }     # `v` is i32 inside the if
// out: 6 0
// Mapping: `?T` is `Option<T>`; the narrowing of the flow is `if let Some(v) = v`.
fn f(v: Option<i32>) -> i32 {
    if let Some(v) = v { return v.wrapping_add(1); }
    0
}

fn main() {
    println!("{} {}", f(Some(5)), f(None));
}
