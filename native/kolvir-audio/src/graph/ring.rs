//! The one queue between an application thread and the render thread.
//!
//! Ported from `CommandRing.cs`, and the constraints are the same because the reason for them is:
//! a render thread with a deadline must never block and must never allocate, so the queue is fixed
//! size, single producer, single consumer, and it *drops* rather than growing. A dropped topology
//! command is a missing edge, so the count is observable rather than silent.
//!
//! The difference from the managed version is what a command is allowed to carry. The managed ring
//! carries a delegate and two node references, which is a pointer to the managed heap and the only
//! reason that ring needs a `Dispose`-safe lifetime. This one carries a fixed-size `Command` that is
//! `Copy`, so a drained command is nothing to release and the queue cannot keep a node alive.

use std::cell::UnsafeCell;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};

/// How many commands fit before the newest is dropped, one slot of which is the empty marker.
pub const RING_CAPACITY: usize = 256;

/// The most commands one quantum applies, so a control thread in a loop cannot starve the walk.
pub const DRAIN_LIMIT: usize = 64;

/// A single-producer, single-consumer queue of fixed-capacity copies.
///
/// The producer is the thread that owns the control side of a graph and the consumer is the thread
/// that renders it. Both may be the same thread - a test does that - and neither may be two threads.
pub struct Ring<T: Copy> {
    /// One per slot, so the producer writing a slot and the consumer reading another are disjoint
    /// even though both hold `&self`.
    entries: Box<[UnsafeCell<T>]>,

    /// The consumer's index: the oldest command, or the tail when the queue is empty.
    head: AtomicUsize,

    /// The producer's index: the next free slot.
    tail: AtomicUsize,

    /// Commands refused for want of room, which is the only thing a full queue may do.
    dropped: AtomicU64,
}

// SAFETY: the only shared mutable state is a slot, and a slot is never both written and read at once
// because the indices that name it are published with release and read with acquire. That is the whole
// contract of the type, and it is why the producer and consumer counts are checked in the tests.
unsafe impl<T: Copy + Send> Sync for Ring<T> {}

// SAFETY: every value in the ring is `Copy`, so handing the ring to another thread hands it copies of
// what it holds rather than aliased references into a caller's stack.
unsafe impl<T: Copy + Send> Send for Ring<T> {}

impl<T: Copy> Ring<T> {
    /// A queue of [`RING_CAPACITY`] slots, every one holding `empty`.
    ///
    /// Allocates once, here, on whichever thread builds the graph - and never again.
    pub fn with_capacity(fill: impl Fn() -> T, capacity: usize) -> Self {
        assert!(capacity > 1, "a ring needs room for at least one command");

        Self {
            entries: (0..capacity).map(|_| UnsafeCell::new(fill())).collect(),
            head: AtomicUsize::new(0),
            tail: AtomicUsize::new(0),
            dropped: AtomicU64::new(0),
        }
    }

    /// How many commands the queue holds without dropping.
    pub fn capacity(&self) -> usize {
        self.entries.len()
    }

    /// How many commands are waiting.
    pub fn len(&self) -> usize {
        let head = self.head.load(Ordering::Acquire);
        let tail = self.tail.load(Ordering::Acquire);

        if tail >= head {
            tail - head
        } else {
            (self.entries.len() - head) + tail
        }
    }

    /// True when nothing is waiting.
    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Queues one command. Called on the control thread only.
    ///
    /// # Returns
    /// False when the queue was full, in which case the command was dropped and counted.
    pub fn push(&self, value: T) -> bool {
        let capacity = self.entries.len();
        let tail = self.tail.load(Ordering::Relaxed);
        let next = (tail + 1) % capacity;

        // One slot stays empty so that "head == tail" is empty rather than full, which is the same
        // trade the managed ring makes: 256 slots hold 255 commands.
        if next == self.head.load(Ordering::Acquire) {
            self.dropped.fetch_add(1, Ordering::Relaxed);
            return false;
        }

        // SAFETY: the consumer only touches slots between head and tail, and `tail` - this one - is
        // the first slot it does not own.
        unsafe { *self.entries[tail].get() = value; }

        // The write above has to be visible before the index that publishes it.
        self.tail.store(next, Ordering::Release);
        true
    }

    /// Takes the oldest command. Called on the render thread only.
    pub fn pop(&self) -> Option<T> {
        let capacity = self.entries.len();
        let head = self.head.load(Ordering::Relaxed);

        if head == self.tail.load(Ordering::Acquire) {
            return None;
        }

        // SAFETY: the producer only writes at `tail`, and head != tail means this slot is between the
        // two indices, so the producer has finished with it. The acquire above is what says so.
        let value = unsafe { *self.entries[head].get() };

        self.head.store((head + 1) % capacity, Ordering::Release);
        Some(value)
    }

    /// How many commands have been dropped for want of room.
    ///
    /// This counts refusals, not losses: a producer that retries loses nothing, and one that does not
    /// has lost exactly this many commands. A render thread never refuses, so on the graph side this
    /// number means what its name says.
    pub fn dropped(&self) -> u64 {
        self.dropped.load(Ordering::Relaxed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicBool;
    use std::sync::Arc;

    fn ring() -> Ring<u32> {
        Ring::with_capacity(|| 0, RING_CAPACITY)
    }

    #[test]
    fn a_command_goes_in_and_comes_out() {
        let ring = ring();

        assert!(ring.is_empty());
        assert!(ring.push(7));
        assert_eq!(1, ring.len());
        assert_eq!(Some(7), ring.pop());
        assert_eq!(None, ring.pop());
        assert!(ring.is_empty());
    }

    #[test]
    fn commands_come_out_in_the_order_they_went_in() {
        let ring = ring();

        for value in 0..10 {
            assert!(ring.push(value));
        }

        for value in 0..10 {
            assert_eq!(Some(value), ring.pop(), "the queue is first in, first out");
        }
    }

    #[test]
    fn a_full_ring_drops_the_newest_and_counts_it() {
        let ring = ring();

        // One slot is the empty marker, so a ring of N holds N - 1.
        for value in 0..(RING_CAPACITY as u32 - 1) {
            assert!(ring.push(value), "{value} is within capacity");
        }

        assert_eq!(0, ring.dropped());
        assert!(!ring.push(999), "the ring is full");
        assert!(!ring.push(1000));

        assert_eq!(2, ring.dropped(), "both refusals are counted");
        assert_eq!(RING_CAPACITY - 1, ring.len(), "and nothing was evicted for them");

        // The oldest command is still the oldest command.
        assert_eq!(Some(0), ring.pop());
    }

    #[test]
    fn a_ring_wraps_around_without_losing_its_order() {
        let ring = ring();

        // Walk the indices past the end of the buffer several times, a few at a time, which is the
        // case a ring gets wrong when the wrap arithmetic is written twice differently.
        for round in 0..20u32 {
            for step in 0..7 {
                assert!(ring.push((round * 7) + step));
            }

            for step in 0..7 {
                assert_eq!(Some((round * 7) + step), ring.pop());
            }
        }
    }

    #[test]
    fn a_producer_and_a_consumer_keep_every_command_they_agree_on() {
        // The one test that says the release/acquire pair is real: a second thread produces while this
        // one drains, and every command that was accepted arrives exactly once and in order. Commands
        // the producer was told to drop are the only ones allowed to be missing.
        const TOTAL: u32 = 20_000;

        let ring = Arc::new(ring());
        let done = Arc::new(AtomicBool::new(false));
        let attempts = Arc::new(AtomicU64::new(0));

        let producer = {
            let ring = Arc::clone(&ring);
            let done = Arc::clone(&done);
            let attempts = Arc::clone(&attempts);

            std::thread::spawn(move || {
                for value in 0..TOTAL {
                    // A full ring refuses rather than blocking, so retry - on this side only.
                    loop {
                        attempts.fetch_add(1, Ordering::Relaxed);

                        if ring.push(value) {
                            break;
                        }

                        std::hint::spin_loop();
                    }
                }

                done.store(true, Ordering::Release);
            })
        };

        let mut received = Vec::with_capacity(TOTAL as usize);

        while !done.load(Ordering::Acquire) || !ring.is_empty() {
            match ring.pop() {
                Some(value) => received.push(value),
                None => std::hint::spin_loop(),
            }
        }

        producer.join().expect("the producer finished");

        assert_eq!(TOTAL as usize, received.len(), "every accepted command arrived");
        assert_eq!(
            (0..TOTAL).collect::<Vec<_>>(),
            received,
            "and arrived in the order it was produced"
        );

        // Refusals are expected - the consumer is slower than the producer at times - and each one is
        // a retry, so the arithmetic has to come out exactly. A ring that lost or duplicated a command
        // instead of refusing it cannot satisfy this.
        assert_eq!(
            TOTAL as u64 + ring.dropped(),
            attempts.load(Ordering::Relaxed),
            "every attempt was either accepted once or refused and retried"
        );
    }
}
