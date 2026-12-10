//! Mixing one connection's planes into the planes a node's input port already summed.
//!
//! Ported from `ChannelMixer.cs`, coefficient for coefficient. `ChannelInterpretation.Speakers`
//! follows the specification's table and the weights are written out rather than derived, because
//! they are what every browser tuned a listener's ear to - a down-mix that "improved" the centre
//! would be a different mix, not a better one.
//!
//! The one structural difference is that planes are slices of a fixed arena rather than pointers, so
//! nothing here can be out of bounds and nothing here allocates.

use super::{FRAMES_PER_QUANTUM, MAX_CHANNELS_PER_PORT};

/// How channel counts that differ are reconciled.
#[derive(Clone, Copy, PartialEq, Eq, Debug, Default)]
pub enum Interpretation {
    /// Spread or fold a signal the way a speaker layout would.
    #[default]
    Speakers,

    /// Carry channels across by index and drop the rest, with no weighting at all.
    Discrete,
}

impl Interpretation {
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Speakers),
            1 => Some(Self::Discrete),
            _ => None,
        }
    }
}

/// Zeroes a port's planes.
pub fn clear(planes: &mut [f32], channels: usize) {
    planes[..channels * FRAMES_PER_QUANTUM].fill(0.0);
}

/// Adds one connection's output into a node's input port.
///
/// `source` and `target` are channel-major: channel `c` starts at `c * FRAMES_PER_QUANTUM`. A
/// connection is added rather than written, so a fan-in needs no help from the node it feeds.
pub fn add(
    source: &[f32],
    source_channels: usize,
    target: &mut [f32],
    target_channels: usize,
    interpretation: Interpretation,
) {
    let frames = FRAMES_PER_QUANTUM;

    debug_assert!(source_channels <= MAX_CHANNELS_PER_PORT);
    debug_assert!(target_channels <= MAX_CHANNELS_PER_PORT);
    debug_assert!(source.len() >= source_channels * frames);
    debug_assert!(target.len() >= target_channels * frames);

    if source_channels == target_channels {
        for channel in 0..source_channels {
            add_plane(target, source, channel, channel, 1.0);
        }

        return;
    }

    if interpretation == Interpretation::Discrete {
        add_discrete(source, source_channels, target, target_channels);
        return;
    }

    match (source_channels, target_channels) {
        // Up-mixing: a mono or stereo signal spread across more channels.
        (1, 2) | (1, 4) => {
            add_plane(target, source, 0, 0, 1.0);
            add_plane(target, source, 0, 1, 1.0);
        }

        // Mono becomes the centre channel: duplicating it into left and right as well would be
        // 3 dB louder than the source, and the specification puts it in C alone.
        (1, 6) => add_plane(target, source, 0, 2, 1.0),

        (2, 4) | (2, 6) => {
            add_plane(target, source, 0, 0, 1.0);
            add_plane(target, source, 1, 1, 1.0);
        }

        (4, 6) => {
            add_plane(target, source, 0, 0, 1.0);
            add_plane(target, source, 1, 1, 1.0);
            add_plane(target, source, 2, 4, 1.0);
            add_plane(target, source, 3, 5, 1.0);
        }

        // Down-mixing: the specification's table, coefficient for coefficient.
        (2, 1) => add_pair(target, source, 0, 1, 0.5),
        (4, 1) => add_quad_to_mono(target, source),
        (6, 1) => add_six_to_mono(target, source),
        (4, 2) => {
            add_pair(target, source, 0, 2, 0.5);
            add_pair(target, source, 1, 3, 0.5);
        }
        (6, 2) => add_six_to_stereo(target, source),
        (6, 4) => add_six_to_quad(target, source),

        _ => add_discrete(source, source_channels, target, target_channels),
    }
}

fn add_discrete(source: &[f32], source_channels: usize, target: &mut [f32], target_channels: usize) {
    let channels = source_channels.min(target_channels);

    for channel in 0..channels {
        add_plane(target, source, channel, channel, 1.0);
    }
}

/// One plane of the source into one plane of the target, weighted.
fn add_plane(target: &mut [f32], source: &[f32], from: usize, to: usize, gain: f32) {
    let frames = FRAMES_PER_QUANTUM;
    let source = &source[from * frames..(from + 1) * frames];
    let target = &mut target[to * frames..(to + 1) * frames];

    for frame in 0..frames {
        target[frame] += source[frame] * gain;
    }
}

/// Two planes summed into one, weighted.
fn add_pair(target: &mut [f32], source: &[f32], first: usize, second: usize, gain: f32) {
    let frames = FRAMES_PER_QUANTUM;
    let first = &source[first * frames..(first + 1) * frames];
    let second = &source[second * frames..(second + 1) * frames];
    let target = &mut target[..frames];

    for frame in 0..frames {
        target[frame] += (first[frame] + second[frame]) * gain;
    }
}

fn add_quad_to_mono(target: &mut [f32], source: &[f32]) {
    let frames = FRAMES_PER_QUANTUM;
    let [l, r, sl, sr] = planes(source, [0, 1, 2, 3]);
    let target = &mut target[..frames];

    for frame in 0..frames {
        target[frame] += 0.25 * (l[frame] + r[frame] + sl[frame] + sr[frame]);
    }
}

fn add_six_to_mono(target: &mut [f32], source: &[f32]) {
    let frames = FRAMES_PER_QUANTUM;
    let [l, r, c, sl, sr] = planes(source, [0, 1, 2, 4, 5]);
    let target = &mut target[..frames];
    let side = 0.70710678f32;

    for frame in 0..frames {
        target[frame] += (side * (l[frame] + r[frame])) + c[frame] + (0.5 * (sl[frame] + sr[frame]));
    }
}

fn add_six_to_stereo(target: &mut [f32], source: &[f32]) {
    let frames = FRAMES_PER_QUANTUM;
    let [l, r, c, sl, sr] = planes(source, [0, 1, 2, 4, 5]);
    let (left, rest) = target.split_at_mut(frames);
    let (right, _) = rest.split_at_mut(frames);
    let side = 0.70710678f32;

    for frame in 0..frames {
        left[frame] += l[frame] + (side * (c[frame] + sl[frame]));
        right[frame] += r[frame] + (side * (c[frame] + sr[frame]));
    }
}

fn add_six_to_quad(target: &mut [f32], source: &[f32]) {
    let frames = FRAMES_PER_QUANTUM;
    let [l, r, c, sl, sr] = planes(source, [0, 1, 2, 4, 5]);

    let (plane0, rest) = target.split_at_mut(frames);
    let (plane1, rest) = rest.split_at_mut(frames);
    let (plane2, rest) = rest.split_at_mut(frames);
    let (plane3, _) = rest.split_at_mut(frames);
    let side = 0.70710678f32;

    for frame in 0..frames {
        plane0[frame] += l[frame] + (side * c[frame]);
        plane1[frame] += r[frame] + (side * c[frame]);
        plane2[frame] += sl[frame];
        plane3[frame] += sr[frame];
    }
}

/// The planes a down-mix names, so each table entry reads like the specification's row.
fn planes<const N: usize>(source: &[f32], indexes: [usize; N]) -> [&[f32]; N] {
    let frames = FRAMES_PER_QUANTUM;

    indexes.map(|index| &source[index * frames..(index + 1) * frames])
}

#[cfg(test)]
mod tests {
    use super::*;

    fn constant(channels: usize, value: f32) -> Vec<f32> {
        vec![value; channels * FRAMES_PER_QUANTUM]
    }

    fn rendered(target: &[f32], channels: usize) -> Vec<f32> {
        (0..channels)
            .map(|channel| target[channel * FRAMES_PER_QUANTUM])
            .collect()
    }

    #[test]
    fn equal_widths_add_plane_for_plane() {
        let source = constant(2, 0.5);
        let mut target = constant(2, 0.25);

        add(&source, 2, &mut target, 2, Interpretation::Speakers);

        assert_eq!(vec![0.75, 0.75], rendered(&target, 2));
    }

    #[test]
    fn mono_becomes_both_speakers_at_full_weight() {
        let source = constant(1, 0.5);
        let mut target = vec![0.0; 2 * FRAMES_PER_QUANTUM];

        add(&source, 1, &mut target, 2, Interpretation::Speakers);

        assert_eq!(vec![0.5, 0.5], rendered(&target, 2));
    }

    #[test]
    fn mono_becomes_the_centre_of_a_six_channel_layout_and_nothing_else() {
        // Duplicating it into L and R as well would be 3 dB louder than the source.
        let source = constant(1, 0.5);
        let mut target = vec![0.0; 6 * FRAMES_PER_QUANTUM];

        add(&source, 1, &mut target, 6, Interpretation::Speakers);

        assert_eq!(vec![0.0, 0.0, 0.5, 0.0, 0.0, 0.0], rendered(&target, 6));
    }

    #[test]
    fn stereo_folds_to_mono_at_half_of_each() {
        let mut source = vec![0.0; 2 * FRAMES_PER_QUANTUM];
        source[..FRAMES_PER_QUANTUM].fill(0.4);
        source[FRAMES_PER_QUANTUM..].fill(0.2);

        let mut target = vec![0.0; FRAMES_PER_QUANTUM];
        add(&source, 2, &mut target, 1, Interpretation::Speakers);

        assert!((target[0] - 0.3).abs() < 1e-7, "got {}", target[0]);
    }

    #[test]
    fn six_folds_to_stereo_with_the_centre_and_surrounds_weighted() {
        let mut source = vec![0.0; 6 * FRAMES_PER_QUANTUM];
        let weights = [0.1f32, 0.2, 0.3, 0.0, 0.4, 0.5];

        for (channel, weight) in weights.iter().enumerate() {
            source[channel * FRAMES_PER_QUANTUM..(channel + 1) * FRAMES_PER_QUANTUM].fill(*weight);
        }

        let mut target = vec![0.0; 2 * FRAMES_PER_QUANTUM];
        add(&source, 6, &mut target, 2, Interpretation::Speakers);

        let side = 0.70710678f32;
        let left = 0.1 + (side * (0.3 + 0.4));
        let right = 0.2 + (side * (0.3 + 0.5));

        assert!((target[0] - left).abs() < 1e-6, "left was {}", target[0]);
        assert!(
            (target[FRAMES_PER_QUANTUM] - right).abs() < 1e-6,
            "right was {}",
            target[FRAMES_PER_QUANTUM]
        );
    }

    #[test]
    fn discrete_carries_channels_across_by_index_and_drops_the_rest() {
        // A stereo signal into a mono port is channel 0 alone, with no half of each: that is the whole
        // difference between the two interpretations, and the reason a caller has to choose.
        let mut source = vec![0.0; 2 * FRAMES_PER_QUANTUM];
        source[..FRAMES_PER_QUANTUM].fill(0.4);
        source[FRAMES_PER_QUANTUM..].fill(0.2);

        let mut target = vec![0.0; FRAMES_PER_QUANTUM];
        add(&source, 2, &mut target, 1, Interpretation::Discrete);

        assert!((target[0] - 0.4).abs() < 1e-7, "got {}", target[0]);
    }

    #[test]
    fn a_width_the_table_does_not_name_falls_back_to_discrete() {
        // Five channels is not a layout the specification names, so the only defined answer is to pass
        // the three that fit and ignore the rest.
        let mut source = vec![0.0; 5 * FRAMES_PER_QUANTUM];

        for channel in 0..5 {
            source[channel * FRAMES_PER_QUANTUM..(channel + 1) * FRAMES_PER_QUANTUM]
                .fill((channel + 1) as f32);
        }

        let mut target = vec![0.0; 2 * FRAMES_PER_QUANTUM];
        add(&source, 5, &mut target, 2, Interpretation::Speakers);

        assert_eq!(vec![1.0, 2.0], rendered(&target, 2));
    }
}
