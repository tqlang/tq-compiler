// Tq:
//   struct Point { let i32 x; let i32 y; func sum() i32 => x + y }
//   let a = new Point(1, 2); let b = a; b.x = 10    # a copy of a struct without a destructor
// out: 3 12
// Mapping: a struct without a destructor and with Copy fields is `Copy`: `let b = a` is a bitwise copy, as in Tq.
#[derive(Clone, Copy)]
struct Point { x: i32, y: i32 }

impl Point {
    fn sum(&self) -> i32 { self.x.wrapping_add(self.y) }
}

fn main() {
    let a = Point { x: 1, y: 2 };
    let mut b = a;
    b.x = 10;
    println!("{} {}", a.sum(), b.sum());
}
