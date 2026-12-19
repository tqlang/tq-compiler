// Tq:
//   struct Animal { virtual func speak() i32 => 1 }   struct Dog extends Animal { override func speak() i32 => 2 }
//   let *Animal a = &dog; a.speak()
// out: 2
// Mapping: a struct that is extended is a trait with a `dyn` reference (the same criterion as PointerInference: the pointee is
// extended/abstract, so the pointer stays Box/`dyn`); the fields of the base are a `base` field.
trait Animal { fn speak(&self) -> i32 { 1 } }
struct Dog;
impl Animal for Dog { fn speak(&self) -> i32 { 2 } }

fn call(a: &dyn Animal) -> i32 { a.speak() }

fn main() {
    println!("{}", call(&Dog));
}
