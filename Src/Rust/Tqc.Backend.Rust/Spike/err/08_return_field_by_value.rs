// Tq (F2: `return h.inner` destroys twice today): func field(Holder h) Tally { return h.inner }
// expect: E0507
struct Tally { amount: i32 }
impl Drop for Tally { fn drop(&mut self) {} }
struct Holder { inner: Tally }

fn field(h: &Holder) -> Tally {
    h.inner
}

fn main() {
    let h = Holder { inner: Tally { amount: 50 } };
    println!("{}", field(&h).amount);
}
