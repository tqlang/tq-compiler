// Tq:
//   let *Tally p = allocator.create(Tally); p.amount = 7; destroy p
// out: 7
// Mapping (checked): an allocator-owned `*T` is a `Box<T>`; `destroy p` is `drop(p)`. With the `GcAllocator` there is no destroy: the
// box is `Box::leak`ed (or an arena that lives until the end of the program).
struct Tally { amount: i32 }
impl Drop for Tally {
    fn drop(&mut self) { println!("{}", self.amount); }
}

fn main() {
    let mut p = Box::new(Tally { amount: 0 });
    p.amount = 7;
    drop(p);
}
