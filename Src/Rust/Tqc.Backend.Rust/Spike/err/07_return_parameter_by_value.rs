// Tq (F2 of the design document: double destroy today, no error):
//   func ident(Tally t) Tally { return t }      # `t` is borrowed by default; the caller destroys it and so does the result
// expect: E0507
// The oracle finds the bug that the compiler still has: a borrowed parameter cannot be handed out as an owned value.
struct Tally { amount: i32 }
impl Drop for Tally { fn drop(&mut self) {} }

fn ident(t: &Tally) -> Tally {
    *t
}

fn main() {
    let a = Tally { amount: 1 };
    let b = ident(&a);
    println!("{}", b.amount);
}
