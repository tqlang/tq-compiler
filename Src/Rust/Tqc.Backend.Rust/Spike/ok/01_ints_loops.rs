// Tq:
//   func sum(i32 n) i32 { let i32 total = 0; for i in 0..n { total = total + (i as i32) }; return total }
// out: 10
// Mapping: locals mutated become `let mut`; `for` over a range is `for i in 0..n`; wrapping arithmetic keeps the .NET semantics.
fn sum(n: i32) -> i32 {
    let mut total: i32 = 0;
    for i in 0..n {
        total = total.wrapping_add(i);
    }
    total
}

fn main() {
    println!("{}", sum(5));
}
