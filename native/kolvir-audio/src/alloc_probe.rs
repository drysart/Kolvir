//! Counts every allocation the render thread makes, so "the render thread does not allocate" is
//! asserted rather than believed.
//!
//! The counters are thread-local, and that is a correction rather than a preference. They used to be
//! global, with a stated assumption: one render is in progress at a time and no other Rust code
//! allocates while it is. `cargo test` broke the second half of that - libtest runs the tests on
//! parallel threads, so another test's `Vec` landed inside the render's window and the assertion
//! failed on two of the three CI legs. The first run of the crate's own suite is what found it.
//!
//! Counting per thread also asks the question that was always meant: what the render thread
//! allocated, not what the process did.

use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

thread_local! {
    /// True while this thread is inside the render body.
    ///
    /// A `Cell` with a `const` initializer, deliberately: this is read from inside the allocator, and
    /// a thread-local that had to allocate or register a destructor before it could be read would be
    /// counting itself.
    static COUNTING: Cell<bool> = const { Cell::new(false) };

    /// How many allocations this thread made while `COUNTING` was true.
    static COUNT: Cell<u64> = const { Cell::new(0) };

    /// How many frees this thread made while `COUNTING` was true.
    ///
    /// The other half of the same promise, and a newer one: a payload that changes while the graph
    /// runs - a curve, a convolver's response - is a box the render half puts down, and a box dropped
    /// there is a free on a thread that is meant to do neither. The allocation counter cannot see that,
    /// so it is counted here.
    static FREED: Cell<u64> = const { Cell::new(0) };
}

pub struct CountingAllocator;

#[inline]
fn note() {
    // `try_with` rather than `with`: inside a global allocator a panic is not an option, and the only
    // way either call fails is a thread whose TLS has already been torn down.
    let _ = COUNTING.try_with(|counting| {
        if counting.get() {
            let _ = COUNT.try_with(|count| count.set(count.get() + 1));
        }
    });
}

#[inline]
fn note_free() {
    let _ = COUNTING.try_with(|counting| {
        if counting.get() {
            let _ = FREED.try_with(|freed| freed.set(freed.get() + 1));
        }
    });
}

unsafe impl GlobalAlloc for CountingAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        note();
        System.alloc(layout)
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        note();
        System.alloc_zeroed(layout)
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        note();
        System.realloc(ptr, layout, new_size)
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        note_free();
        System.dealloc(ptr, layout)
    }
}

#[global_allocator]
static ALLOCATOR: CountingAllocator = CountingAllocator;

/// Starts counting on the calling thread, from zero. Called on the render thread, from `render`.
pub fn begin() {
    let _ = COUNT.try_with(|count| count.set(0));
    let _ = FREED.try_with(|freed| freed.set(0));
    let _ = COUNTING.try_with(|counting| counting.set(true));
}

/// Stops counting on the calling thread and returns what it counted.
pub fn end() -> u64 {
    let _ = COUNTING.try_with(|counting| counting.set(false));
    COUNT.try_with(Cell::get).unwrap_or(0)
}

/// How many frees the last counted region made, which is what `end` was not needed to answer.
///
/// Test-only: the allocation count is what the render path itself reports, and a free is a question
/// only a test asks.
#[cfg(test)]
pub fn frees() -> u64 {
    FREED.try_with(Cell::get).unwrap_or(0)
}
