// Tq (error "The address of 'x' outlives the function"): func f() *S { let x = new S(); return &x }
// expect: E0515
struct S { v: i32 }

fn f<'a>() -> &'a mut S {
    let mut x = S { v: 1 };
    &mut x
}

fn main() {
    f().v = 2;
}
