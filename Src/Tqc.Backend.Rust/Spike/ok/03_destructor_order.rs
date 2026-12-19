// Tq:
//   struct Tally { let i32 amount; destructor() { log(amount) } }
//   { let a = new Tally(1); let b = new Tally(2); destroy a; take(new Tally(3)); }   # take(Tally t) borrows
// out: 1 3 2
// Mapping: `destructor()` is `impl Drop`; `destroy x` is `drop(x)`; a temporary passed as argument dies at the end of the statement
// (what `fix/destructor-temporaries` does by hand); locals die in reverse order of declaration.
struct Tally { amount: i32 }
impl Drop for Tally {
    fn drop(&mut self) { print!("{} ", self.amount); }
}

fn take(_t: &Tally) {}

fn scope() {
    let a = Tally { amount: 1 };
    let _b = Tally { amount: 2 };
    drop(a);
    take(&Tally { amount: 3 });
}

fn main() {
    scope();
    println!();
}
