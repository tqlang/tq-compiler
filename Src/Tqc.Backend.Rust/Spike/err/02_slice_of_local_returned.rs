// Tq (found by the analysis and now an error of SliceEscapeChecker):
//   func leakSlice() []i32 { let [4]i32 a = [1,2,3,4]; return a[0..2] }
// expect: E0515
fn leak_slice() -> &'static [i32] {
    let a = [1, 2, 3, 4];
    &a[0..2]
}

fn main() {
    println!("{}", leak_slice()[0]);
}
