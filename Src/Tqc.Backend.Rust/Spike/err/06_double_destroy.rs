// Tq: let t = new Tally(60); destroy t; destroy t        (already an error: "'t' is already destroyed")
// expect: E0382
struct Tally { amount: i32 }
impl Drop for Tally { fn drop(&mut self) {} }

fn main() {
    let t = Tally { amount: 60 };
    drop(t);
    drop(t);
}
