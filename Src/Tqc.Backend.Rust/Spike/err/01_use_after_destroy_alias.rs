// Tq (the case that compiled before and is now an error of LifetimeChecker):
//   let t = new Tally(70); let u = t; destroy t; return u.amount
// expect: E0505
// rustc: `let u = &t` borrows; `drop(t)` while `u` is alive is E0505. The oracle finds what the LifetimeChecker now finds.
struct Tally { amount: i32 }
impl Drop for Tally { fn drop(&mut self) {} }

fn main() {
    let t = Tally { amount: 70 };
    let u = &t;
    drop(t);
    println!("{}", u.amount);
}
