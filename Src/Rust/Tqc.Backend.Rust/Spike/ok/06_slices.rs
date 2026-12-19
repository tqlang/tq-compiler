// Tq:
//   func firstTwo([]i32 s) []i32 => s[0..2]
//   let [4]i32 numbers = [1,2,3,4]; let []i32 all = &numbers; memorySum(firstTwo(all)) + memorySum(numbers[2..4])
// out: 10
// Mapping: `[]T` is `&[T]` (`&mut [T]` when written); the elided lifetime ties the result to the parameter, as the call-taint rule of
// SliceEscapeChecker does.
fn first_two(s: &[i32]) -> &[i32] { &s[0..2] }

fn sum(s: &[i32]) -> i32 { s.iter().fold(0i32, |a, b| a.wrapping_add(*b)) }

fn main() {
    let numbers = [1, 2, 3, 4];
    let all: &[i32] = &numbers;
    println!("{}", sum(first_two(all)) + sum(&numbers[2..4]));
}
