// Tq:
//   func bump(*Counter c) { c.value = c.value + 1 }
//   let c = new Counter(); bump(&c); bump(&c)
// out: 2
// Mapping: a `*S` of representation Ref is `&mut S`; `&c` of a local is `&mut c` (the local is `mut`).
struct Counter { value: i32 }

fn bump(c: &mut Counter) { c.value += 1; }

fn main() {
    let mut c = Counter { value: 0 };
    bump(&mut c);
    bump(&mut c);
    println!("{}", c.value);
}
