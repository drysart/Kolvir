//! The ring a streamed clip's feeder fills and the walk drains, and the flags the two share.
//!
//! This is the managed `AudioStreamRing` transcribed, plus the state a source keeps across the boundary
//! between a decoder on one thread and the walk on another. Both are one object because they are one
//! synchronisation story: the ring has two counts that each move in one direction, and everything else
//! here is a flag that only one side writes.
//!
//! The division of labour is the port's, not this file's: **the ring and everything the walk does with
//! it are here; the decoder is not.** A decoder is a `Stream` and a codec, which is I/O and somebody
//! else's format - so the caller reads its frames and hands them over with
//! [`StreamRing::write`], and answers the questions only it can answer: is there a pass length, has the
//! input ended, did the decoder fault. What that leaves in here is the part that decides what the sound
//! is, which is the part being ported.

use std::cell::UnsafeCell;
use std::sync::atomic::{AtomicI32, AtomicI64, AtomicU64, Ordering};

/// How many frames a feeder hands over at a time, as the managed node's `BlockFrames`.
///
/// It is the grain of everything on the far side of the ring: how much the caller reads at once, how
/// much room a feeder waits for, and why a starved quantum is milliseconds rather than a second.
pub const STREAM_BLOCK_FRAMES: usize = 1024;

/// How deep a stream's ring is for a source rate: half a second, but no smaller than two blocks.
///
/// The managed node's own sizing, and it is a subject of a test there - deep enough that a slow decode
/// is absorbed, shallow enough that a seek's refill stays short.
pub fn stream_capacity_frames(source_rate: u32) -> usize {
    STREAM_BLOCK_FRAMES
        .max((source_rate as usize) / 2)
        .max(STREAM_BLOCK_FRAMES * 2)
}

/// The bounded ring: interleaved `f32` frames, with one producer and one consumer.
///
/// Frames are numbered absolutely - a frame's number is how many have ever been written before it - so a
/// reader can name one, a seek can renumber the ring, and nothing is recomputed at a wrap. The index
/// inside the storage is the number masked to the capacity, which is rounded up to a power of two.
pub struct StreamRing {
    data: UnsafeCell<Box<[f32]>>,
    channels: usize,
    capacity: usize,
    mask: usize,
    read: AtomicI64,
    write: AtomicI64,
}

// SAFETY: the samples are written only by the producer, which publishes the write count afterwards with
// a release, and read only by the consumer, which reads that count with an acquire first. Nothing else
// touches them, and neither count is written by both sides.
unsafe impl Sync for StreamRing {}

impl StreamRing {
    /// Creates a ring for `channels` channels holding `capacity_frames` frames, rounded up to a power of
    /// two.
    pub fn new(channels: usize, capacity_frames: usize) -> Option<Self> {
        if channels == 0 || capacity_frames < 2 {
            return None;
        }

        let mut capacity = 1;

        while capacity < capacity_frames {
            capacity <<= 1;
        }

        Some(Self {
            data: UnsafeCell::new(vec![0.0f32; capacity * channels].into_boxed_slice()),
            channels,
            capacity,
            mask: capacity - 1,
            read: AtomicI64::new(0),
            write: AtomicI64::new(0),
        })
    }

    /// How many channels each frame has.
    pub fn channels(&self) -> usize {
        self.channels
    }

    /// How many frames the ring holds before it is full.
    pub fn capacity_frames(&self) -> usize {
        self.capacity
    }

    /// How many frames have ever been written, which is the number the next one will have.
    pub fn written_frames(&self) -> i64 {
        self.write.load(Ordering::Acquire)
    }

    /// How many frames have been consumed, which is the number of the oldest frame still readable.
    pub fn read_frames(&self) -> i64 {
        self.read.load(Ordering::Acquire)
    }

    /// How many frames are waiting to be read.
    pub fn available_frames(&self) -> i64 {
        self.written_frames() - self.read_frames()
    }

    /// How many frames would fit before the ring is full.
    pub fn free_frames(&self) -> i64 {
        self.capacity as i64 - self.available_frames()
    }

    /// Appends interleaved frames, as many as fit, and answers with how many that was.
    pub fn write(&self, interleaved: &[f32]) -> usize {
        let offered = interleaved.len() / self.channels;

        if offered == 0 {
            return 0;
        }

        let write = self.written_frames();
        let read = self.read_frames();
        let room = (self.capacity as i64 - (write - read)).max(0) as usize;
        let free = offered.min(room);

        if free == 0 {
            return 0;
        }

        for frame in 0..free {
            let at = (((write as usize) + frame) & self.mask) * self.channels;

            // SAFETY: these frames are at or above the write count, which is the line a reader may not
            // cross until the store below publishes them.
            unsafe {
                let base = (*self.data.get()).as_mut_ptr();

                std::ptr::copy_nonoverlapping(
                    interleaved.as_ptr().add(frame * self.channels),
                    base.add(at),
                    self.channels,
                );
            }
        }

        // The samples, then the count that makes them reachable.
        self.write.store(write + free as i64, Ordering::Release);

        free
    }

    /// One sample of one frame, by absolute frame number.
    ///
    /// # Safety
    /// The caller must have checked that `frame` is below the write count and that `channel` is below
    /// the channel count - which is what a read of a ring is.
    pub unsafe fn sample(&self, frame: i64, channel: usize) -> f32 {
        // SAFETY: the caller promises the frame is published, and a published frame is one the
        // producer has finished writing.
        unsafe {
            *(*self.data.get())
                .as_ptr()
                .add((((frame as usize) & self.mask) * self.channels) + channel)
        }
    }

    /// Releases every frame numbered below `frame`.
    pub fn advance_to(&self, frame: i64) {
        let write = self.written_frames();
        let target = frame.min(write);

        if target > self.read_frames() {
            self.read.store(target, Ordering::Release);
        }
    }

    /// Empties the ring and renumbers it, which is what a seek does.
    pub fn clear(&self, frame: i64) {
        self.read.store(frame, Ordering::Release);
        self.write.store(frame, Ordering::Release);
    }
}

/// One stream source's ring and the flags that cross between its caller's thread and the walk.
///
/// Every field that two threads touch is an atomic, and no two threads write the same one: the caller
/// writes the ring's samples and its own count of what it has fed, the walk writes the read count and
/// what it has played, and the transport times are the caller's alone. That is the whole of the
/// synchronisation, and it is why the walk never waits for a decode.
pub struct StreamData {
    ring: StreamRing,
    /// The rate the frames in the ring are at, which is what the walk advances its position by.
    source_rate: u32,
    /// The frames one pass holds, from the decoder's declared length, or zero when it declares none.
    loop_frames: i64,
    /// How many frames of the pass in progress have been fed, which is what a wrap is measured against.
    decoded_this_pass: AtomicI64,
    /// How many times the caller has wrapped, and how many quanta ran dry.
    wraps: AtomicI64,
    underruns: AtomicI64,
    /// The position the walk has reached, in source frames.
    played: AtomicI64,
    /// One when the last quantum played silence for want of frames.
    buffering: AtomicI32,
    /// One once the caller has started it, and one once the walk has run out or been stopped. Both are
    /// here rather than in the node because the caller has to be able to clear them: a resume clears
    /// the stop and the finish, and a start is the caller's call.
    started: AtomicI32,
    finished: AtomicI32,
    /// One while the source is paused: silence that advances nothing.
    parked: AtomicI32,
    /// One when the caller has no more frames to give for this pass.
    input_ended: AtomicI32,
    /// One when the decoder failed.
    faulted: AtomicI32,
    /// One when the caller wants the input wrapped instead of ending.
    looping: AtomicI32,
    /// The seek handshake: the caller asks, the walk plays silence, the caller finishes and reports.
    seek_requested: AtomicI32,
    seek_applied: AtomicI32,
    seek_target: AtomicI64,
    /// When playback begins and ends, in context seconds, as `f64` bits - the caller's to set and the
    /// walk's to read, which is the same arrangement the managed node has.
    start_time: AtomicU64,
    stop_time: AtomicU64,
}

// SAFETY: as `StreamRing`, and for the same reason - each atomic has one writer, and the samples are
// the ring's business rather than this struct's.
unsafe impl Sync for StreamData {}

impl StreamData {
    /// Creates one stream source's shared state.
    pub fn new(
        channels: usize,
        source_rate: u32,
        loop_frames: i64,
        looping: bool,
    ) -> Option<Box<Self>> {
        let ring = StreamRing::new(channels, stream_capacity_frames(source_rate))?;

        Some(Box::new(Self {
            ring,
            source_rate,
            loop_frames: loop_frames.max(0),
            decoded_this_pass: AtomicI64::new(0),
            wraps: AtomicI64::new(0),
            underruns: AtomicI64::new(0),
            played: AtomicI64::new(0),
            buffering: AtomicI32::new(0),
            started: AtomicI32::new(0),
            finished: AtomicI32::new(0),
            parked: AtomicI32::new(0),
            input_ended: AtomicI32::new(0),
            faulted: AtomicI32::new(0),
            looping: AtomicI32::new(if looping { 1 } else { 0 }),
            seek_requested: AtomicI32::new(0),
            seek_applied: AtomicI32::new(0),
            seek_target: AtomicI64::new(0),
            start_time: AtomicU64::new(f64::INFINITY.to_bits()),
            stop_time: AtomicU64::new(f64::INFINITY.to_bits()),
        }))
    }

    /// The ring, for a write or for the walk.
    pub fn ring(&self) -> &StreamRing {
        &self.ring
    }

    /// The rate the frames in the ring are at.
    pub fn source_rate(&self) -> u32 {
        self.source_rate
    }

    /// The frames one pass holds, or zero when the caller declared no length.
    pub fn loop_frames(&self) -> i64 {
        self.loop_frames
    }

    pub fn decoded_this_pass(&self) -> i64 {
        self.decoded_this_pass.load(Ordering::Acquire)
    }

    pub fn wraps(&self) -> i64 {
        self.wraps.load(Ordering::Acquire)
    }

    pub fn underruns(&self) -> i64 {
        self.underruns.load(Ordering::Acquire)
    }

    pub fn played(&self) -> i64 {
        self.played.load(Ordering::Acquire)
    }

    pub fn buffering(&self) -> bool {
        self.buffering.load(Ordering::Acquire) != 0
    }

    pub fn started(&self) -> bool {
        self.started.load(Ordering::Acquire) != 0
    }

    pub fn finished(&self) -> bool {
        self.finished.load(Ordering::Acquire) != 0
    }

    pub fn set_started(&self) {
        self.started.store(1, Ordering::Release);
    }

    pub fn set_finished(&self, finished: bool) {
        self.finished
            .store(if finished { 1 } else { 0 }, Ordering::Release);
    }

    pub fn parked(&self) -> bool {
        self.parked.load(Ordering::Acquire) != 0
    }

    pub fn input_ended(&self) -> bool {
        self.input_ended.load(Ordering::Acquire) != 0
    }

    pub fn faulted(&self) -> bool {
        self.faulted.load(Ordering::Acquire) != 0
    }

    pub fn looping(&self) -> bool {
        self.looping.load(Ordering::Acquire) != 0
    }

    pub fn seek_requested(&self) -> bool {
        self.seek_requested.load(Ordering::Acquire) != 0
    }

    pub fn seek_applied(&self) -> bool {
        self.seek_applied.load(Ordering::Acquire) != 0
    }

    pub fn seek_target(&self) -> i64 {
        self.seek_target.load(Ordering::Acquire)
    }

    pub fn start_time(&self) -> f64 {
        f64::from_bits(self.start_time.load(Ordering::Acquire))
    }

    pub fn stop_time(&self) -> f64 {
        f64::from_bits(self.stop_time.load(Ordering::Acquire))
    }

    /// Sets the time playback begins, which may be in the past, the present or the future.
    pub fn set_start_time(&self, when: f64) {
        self.start_time.store(when.to_bits(), Ordering::Release);
    }

    pub fn set_stop_time(&self, when: f64) {
        self.stop_time.store(when.to_bits(), Ordering::Release);
    }

    pub fn set_parked(&self, parked: bool) {
        self.parked
            .store(if parked { 1 } else { 0 }, Ordering::Release);
    }

    pub fn set_faulted(&self) {
        self.faulted.store(1, Ordering::Release);
    }

    pub fn set_looping(&self, looping: bool) {
        self.looping
            .store(if looping { 1 } else { 0 }, Ordering::Release);

        if looping {
            // A pass that ran to its end left the source believing the input was spent, and a source
            // that believed that after a rewind would play nothing.
            self.input_ended.store(0, Ordering::Release);
        }
    }

    /// Marks the end of the input as already reached, which is how a spent pass stops waiting.
    pub fn mark_input_ended(&self) {
        self.input_ended.store(1, Ordering::Release);
    }

    /// Asks the walk to play silence until the caller has refilled from `frame`.
    pub fn request_seek(&self, frame: i64) {
        self.seek_target.store(frame.max(0), Ordering::Release);
        self.buffering.store(1, Ordering::Release);
        self.seek_requested.store(1, Ordering::Release);
    }

    /// The seek's second half: the ring is renumbered and the walk may read again.
    pub fn finish_seek(&self, frame: i64) {
        self.ring.clear(frame);
        self.decoded_this_pass.store(frame, Ordering::Release);
        self.seek_requested.store(0, Ordering::Release);
        self.seek_applied.store(1, Ordering::Release);
    }

    /// Whether the caller should wrap: a looping source whose whole pass has been fed.
    ///
    /// The caller checks that there is room for another block first, which is what keeps the wrap a
    /// refill behind the tail rather than a gap in it.
    pub fn wants_wrap(&self) -> bool {
        self.looping() && self.loop_frames > 0 && self.decoded_this_pass() >= self.loop_frames
    }

    /// Records that the caller has seeked back to the start: a pass of its own, counted.
    pub fn wrapped(&self) {
        self.decoded_this_pass.store(0, Ordering::Release);
        self.wraps.fetch_add(1, Ordering::AcqRel);
    }

    /// Counts the frames the caller has just fed into the pass in progress.
    pub fn note_fed(&self, frames: usize) {
        self.decoded_this_pass
            .fetch_add(frames as i64, Ordering::AcqRel);
    }

    /// The walk's own: where it has read to, and whether the last quantum ran dry.
    pub fn set_played(&self, frames: i64) {
        self.played.store(frames, Ordering::Release);
    }

    pub fn set_buffering(&self, buffering: bool) {
        self.buffering
            .store(if buffering { 1 } else { 0 }, Ordering::Release);
    }

    pub fn note_underrun(&self) {
        self.underruns.fetch_add(1, Ordering::AcqRel);
    }

    /// Takes the seek the caller has finished, once, so the walk can adopt it.
    pub fn take_seek(&self) -> Option<i64> {
        if !self.seek_applied() || self.seek_requested() {
            return None;
        }

        self.seek_applied.store(0, Ordering::Release);

        Some(self.seek_target())
    }
}
