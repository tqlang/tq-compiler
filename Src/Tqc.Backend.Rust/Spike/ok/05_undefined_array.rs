// Tq:
//   let [3]Tally items = ∅; items[0] = ...; items[2] = ...; items[1] = ...; items[0] = new Tally(4)
// out: 1 3 2 4   (the replaced element, then the array from the last)
// Mapping (checked): `[Option<T>; N]` and an `unwrap` check where the array goes out of scope: the same exception as the bit mask of Tq.
// Dropping an `Option` replaced by assignment destroys the old element; `[Option<T>; N]` drops from the first, so the end order differs
// from Tq (last to first): the backend must drop explicitly from the last.
struct Tally { amount: i32 }
impl Drop for Tally {
    fn drop(&mut self) { print!("{} ", self.amount); }
}

fn main() {
    let mut items: [Option<Tally>; 3] = [None, None, None];
    items[0] = Some(Tally { amount: 1 });
    items[2] = Some(Tally { amount: 3 });
    items[1] = Some(Tally { amount: 2 });
    items[0] = Some(Tally { amount: 4 });
    for i in (0..3).rev() {
        let element = items[i].take().expect("element was declared with ∅ and has no value");
        drop(element);
    }
    println!();
}
