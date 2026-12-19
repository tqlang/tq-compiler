// Tq:
//   func g() { defer log("a"); defer log("b"); log("body") }
// out: body b a
// Mapping: `defer` is a guard whose `Drop` runs the block, so it runs on every exit and in reverse order, as in Tq.
struct Defer<F: FnMut()>(F);
impl<F: FnMut()> Drop for Defer<F> {
    fn drop(&mut self) { (self.0)(); }
}

fn g() {
    let _a = Defer(|| print!("a "));
    let _b = Defer(|| print!("b "));
    print!("body ");
}

fn main() {
    g();
    println!();
}
