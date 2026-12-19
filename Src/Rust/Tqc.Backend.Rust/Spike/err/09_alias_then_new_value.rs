// Tq (D4: today the new `Tally(72)` is leaked, nobody destroys it):
//   let t = new Tally(71); let u = t; u = new Tally(72)
// expect: E0308
// Rust refuses to give an owned value to a name that is a borrow: the type of `u` is `&Tally`.
struct Tally { amount: i32 }
impl Drop for Tally { fn drop(&mut self) {} }

fn main() {
    let t = Tally { amount: 71 };
    let mut u = &t;
    u = Tally { amount: 72 };
    println!("{}", u.amount);
}
