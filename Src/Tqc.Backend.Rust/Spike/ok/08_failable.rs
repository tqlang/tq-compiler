// Tq:
//   func half(i32 n) !i32 { if (n % 2 != 0) throw new Odd(); return n / 2 }
//   func quarter(i32 n) !i32 { return half(try half(n)) }
//   quarter(8) catch { break -1 }; quarter(6) catch { break -1 }
// out: 2 -1
// Mapping: `!T` is `Result<T, E>`, `try` is `?`, `catch { break v }` is `unwrap_or` / `match`.
#[derive(Debug)]
struct Odd;

fn half(n: i32) -> Result<i32, Odd> {
    if n % 2 != 0 { return Err(Odd); }
    Ok(n / 2)
}

fn quarter(n: i32) -> Result<i32, Odd> { half(half(n)?) }

fn main() {
    let a = match quarter(8) { Ok(v) => v, Err(_) => -1 };
    let b = match quarter(6) { Ok(v) => v, Err(_) => -1 };
    println!("{} {}", a, b);
}
