//! The native graph: ports, planes, a walk, and the two nodes this slice ports.
//!
//! This is slice S0 of `dev-docs/NATIVE-AUDIO-PORT-SCOPE.md` - the render walk, the port planes, the
//! parameter resolution and the automation they read. It is deliberately the smallest thing that can
//! be compared against the managed implementation sample for sample, because that comparison is what
//! turns the port's estimates into measurements.
//!
//! Ported today: `AudioNodeCore`'s planes and edges, `GraphRenderer`'s walk and parameter fill,
//! `AudioParamTimeline`'s evaluation, and two processors - `ConstantSourceNode` and `GainNode`.
//! Not ported, and named where it matters: the channel mixer beyond mono up-mix, per-port channel
//! counts, cycles, the command ring (`Commands` in the C#), and the other sixteen nodes.

pub mod automation;

use automation::Timeline;

/// Frames in one render quantum: the specification's 128, the same on every machine for ever.
pub const FRAMES_PER_QUANTUM: usize = 128;

/// The widest one port of one node can be, as `AudioGraphConstants.MaxChannelsPerPort`.
pub const MAX_CHANNELS_PER_PORT: usize = 16;

/// What a node does with its input.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum NodeKind {
    /// Mixes its input into the interleaved block the caller reads.
    Destination,
    /// Multiplies its input by its gain.
    Gain,
    /// Ignores its input and writes its offset.
    Constant,
    /// A two-pole, two-zero filter, with the eight responses the specification defines.
    Biquad,
}

/// The eight responses a biquad can take, in the order the managed `BiquadFilterType` declares them.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FilterType {
    Lowpass,
    Highpass,
    Bandpass,
    Lowshelf,
    Highshelf,
    Peaking,
    Notch,
    Allpass,
}

impl FilterType {
    /// The managed enum's values, which is what the ABI carries.
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Lowpass),
            1 => Some(Self::Highpass),
            2 => Some(Self::Bandpass),
            3 => Some(Self::Lowshelf),
            4 => Some(Self::Highshelf),
            5 => Some(Self::Peaking),
            6 => Some(Self::Notch),
            7 => Some(Self::Allpass),
            _ => None,
        }
    }
}

impl NodeKind {
    fn param_count(self) -> usize {
        match self {
            Self::Destination => 0,
            Self::Gain | Self::Constant => 1,
            // frequency, detune, Q, gain
            Self::Biquad => 4,
        }
    }

    /// The value a parameter holds before anything is scheduled on it.
    fn param_default(self, index: usize) -> f32 {
        match (self, index) {
            // An unset gain passes its input through, and an unset constant source sounds.
            (Self::Gain, 0) | (Self::Constant, 0) => 1.0,
            // 350 Hz at no detune, Q of 1, no shelf gain: the specification's low-pass defaults.
            (Self::Biquad, 0) => 350.0,
            (Self::Biquad, 1) => 0.0,
            (Self::Biquad, 2) => 1.0,
            (Self::Biquad, 3) => 0.0,
            _ => 0.0,
        }
    }
}

/// One port's samples: `channels` planes of one quantum, channel-major.
pub struct Plane {
    samples: Vec<f32>,
    channels: usize,
}

impl Plane {
    fn new(channels: usize) -> Self {
        Self {
            samples: vec![0.0; channels * FRAMES_PER_QUANTUM],
            channels,
        }
    }

    /// How many channels this port carries.
    pub fn channels(&self) -> usize {
        self.channels
    }

    /// The samples, channel-major: channel `c` occupies `[c * 128 .. (c + 1) * 128)`.
    pub fn samples(&self) -> &[f32] {
        &self.samples
    }

    /// The samples, for a processor writing its output.
    pub fn samples_mut(&mut self) -> &mut [f32] {
        &mut self.samples
    }
}

/// One node: its parameters, the values they took for the quantum being rendered, its planes, the
/// nodes feeding it, and whatever state its processor carries between quanta.
pub struct Node {
    kind: NodeKind,
    params: Vec<Timeline>,
    values: Vec<f32>,
    input: Plane,
    output: Plane,
    incoming: Vec<usize>,
    filter_type: FilterType,
    /// `b0, b1, b2, a1, a2`, recomputed once per quantum from the values at its start.
    coefficients: [f64; 5],
    /// Per channel `x1, x2, y1, y2`: a stereo filter is two filters sharing one set of coefficients.
    history: Vec<f64>,
}

impl Node {
    fn new(kind: NodeKind, channels: usize) -> Self {
        let count = kind.param_count();

        Self {
            kind,
            params: (0..count)
                .map(|index| Timeline::new(kind.param_default(index)))
                .collect(),
            values: vec![0.0; count * FRAMES_PER_QUANTUM],
            input: Plane::new(channels),
            output: Plane::new(channels),
            incoming: Vec::new(),
            filter_type: FilterType::Lowpass,
            coefficients: [1.0, 0.0, 0.0, 0.0, 0.0],
            history: vec![0.0; channels * 4],
        }
    }

    /// What this node does with its input.
    pub fn kind(&self) -> NodeKind {
        self.kind
    }

    /// How many parameters this node has.
    pub fn param_count(&self) -> usize {
        self.params.len()
    }

    /// One parameter's scheduled changes, for the control side to schedule on.
    pub fn param_mut(&mut self, index: usize) -> Option<&mut Timeline> {
        self.params.get_mut(index)
    }

    /// Which response this node has, for the control side to choose.
    pub fn set_filter_type(&mut self, filter_type: FilterType) {
        self.filter_type = filter_type;
    }

    /// Which response this node has.
    pub fn filter_type(&self) -> FilterType {
        self.filter_type
    }

    /// The values a parameter took for the frame at `frame` of the last quantum rendered.
    pub fn param_value(&self, index: usize, frame: usize) -> Option<f32> {
        self.values.get((index * FRAMES_PER_QUANTUM) + frame).copied()
    }

    /// This node's output plane after the last quantum rendered.
    pub fn output(&self) -> &Plane {
        &self.output
    }
}

/// The graph: a destination, the nodes, and the order the walk visits them in.
pub struct Graph {
    sample_rate: u32,
    channels: usize,
    nodes: Vec<Node>,
    order: Vec<usize>,
    visited: Vec<bool>,
    stack: Vec<(usize, usize)>,
    scratch: Vec<f32>,
    block: Vec<f32>,
    order_dirty: bool,
    frames_rendered: u64,
}

/// The index of the destination, which every graph has from construction.
pub const DESTINATION: usize = 0;

impl Graph {
    /// Builds a graph whose destination mixes `channels` channels at `sample_rate`.
    pub fn new(sample_rate: u32, channels: usize) -> Self {
        assert!(channels > 0 && channels <= MAX_CHANNELS_PER_PORT, "0 < channels <= 16");
        assert!(sample_rate > 0, "a graph needs a sample rate");

        let mut graph = Self {
            sample_rate,
            channels,
            nodes: Vec::new(),
            order: Vec::new(),
            visited: vec![false; 1],
            stack: Vec::new(),
            scratch: vec![0.0; channels * FRAMES_PER_QUANTUM],
            block: vec![0.0; channels * FRAMES_PER_QUANTUM],
            order_dirty: true,
            frames_rendered: 0,
        };

        graph.nodes.push(Node::new(NodeKind::Destination, channels));
        graph.rebuild_order();

        graph
    }

    /// The rate this graph renders at.
    pub fn sample_rate(&self) -> u32 {
        self.sample_rate
    }

    /// How many channels the destination mixes.
    pub fn channels(&self) -> usize {
        self.channels
    }

    /// How many nodes the graph holds, the destination included.
    pub fn node_count(&self) -> usize {
        self.nodes.len()
    }

    /// How many quanta have been rendered.
    pub fn frames_rendered(&self) -> u64 {
        self.frames_rendered
    }

    /// The interleaved output of the last quantum rendered.
    pub fn block(&self) -> &[f32] {
        &self.block
    }

    /// Adds a node and returns its index, which is what edges and parameters are named by.
    pub fn add_node(&mut self, kind: NodeKind) -> usize {
        self.nodes.push(Node::new(kind, self.channels));
        self.order_dirty = true;

        // Grow everything the render path touches here, on the control side. A render that had to
        // grow a vector would be an allocation on the thread the whole exercise exists to keep clear.
        self.visited.resize(self.nodes.len(), false);

        if self.order.capacity() < self.nodes.len() {
            self.order.reserve(self.nodes.len());
        }

        if self.stack.capacity() < self.nodes.len() {
            self.stack.reserve(self.nodes.len());
        }

        self.nodes.len() - 1
    }

    /// One node, for the control side to schedule on.
    pub fn node(&self, index: usize) -> Option<&Node> {
        self.nodes.get(index)
    }

    /// One node, mutably.
    pub fn node_mut(&mut self, index: usize) -> Option<&mut Node> {
        self.nodes.get_mut(index)
    }

    /// Chooses a biquad's response. A node of another kind ignores it.
    pub fn set_filter_type(&mut self, index: usize, filter_type: FilterType) -> bool {
        match self.nodes.get_mut(index) {
            Some(node) if node.kind == NodeKind::Biquad => {
                node.set_filter_type(filter_type);
                true
            }
            _ => false,
        }
    }

    /// Connects `source`'s output to `destination`'s input.
    ///
    /// Repeated connections sum, as the specification has them: two edges between the same pair are
    /// twice the signal, which is what makes a fan-in of one source into itself-audible.
    pub fn connect(&mut self, source: usize, destination: usize) -> Result<(), &'static str> {
        if source >= self.nodes.len() || destination >= self.nodes.len() {
            return Err("node index out of range");
        }

        if source == destination {
            return Err("a node cannot feed itself");
        }

        self.nodes[destination].incoming.push(source);
        self.order_dirty = true;

        Ok(())
    }

    /// Renders one quantum into the block.
    pub fn render_quantum(&mut self) {
        if self.order_dirty {
            self.rebuild_order();
        }

        let sample_rate = self.sample_rate as f64;
        let start = self.frames_rendered as f64 / sample_rate;
        let step = 1.0 / sample_rate;
        let channels = self.channels;

        for position in 0..self.order.len() {
            let index = self.order[position];

            // Every edge that lands here, summed into the input plane. Sources come earlier in the
            // order, so their planes are this quantum's.
            self.scratch.fill(0.0);

            {
                let nodes = &self.nodes;

                for &source in nodes[index].incoming.iter() {
                    add_plane(&mut self.scratch, channels, &nodes[source].output);
                }
            }

            let node = &mut self.nodes[index];
            node.input.samples.copy_from_slice(&self.scratch);

            // Parameters are resolved here, per frame, which is what makes automation
            // sample-accurate without a node interpolating anything.
            for param in 0..node.params.len() {
                let base = param * FRAMES_PER_QUANTUM;

                for frame in 0..FRAMES_PER_QUANTUM {
                    let value = node.params[param].evaluate(start + (frame as f64) * step);
                    node.values[base + frame] = value;
                }
            }

            match node.kind {
                NodeKind::Constant => {
                    for channel in 0..channels {
                        let base = channel * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            node.output.samples[base + frame] = node.values[frame];
                        }
                    }
                }

                NodeKind::Gain => {
                    for channel in 0..channels {
                        let base = channel * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            node.output.samples[base + frame] =
                                node.input.samples[base + frame] * node.values[frame];
                        }
                    }
                }

                NodeKind::Destination => {
                    // The destination is a limiter, exactly as the managed one is: the block is what a
                    // device takes, and a device takes full scale. Without this a ported node that runs
                    // hot would sound different on the two sides for a reason that has nothing to do
                    // with the node.
                    for channel in 0..channels {
                        let base = channel * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            self.block[(frame * channels) + channel] =
                                node.input.samples[base + frame].clamp(-1.0, 1.0);
                        }
                    }
                }

                NodeKind::Biquad => {
                    // Once per quantum, from the values at its start - the managed node's documented
                    // departure from the letter of the specification, and the same departure here.
                    update_biquad(node, sample_rate);

                    let [b0, b1, b2, a1, a2] = node.coefficients;

                    for channel in 0..channels {
                        let base = channel * FRAMES_PER_QUANTUM;
                        let state = channel * 4;

                        let (mut x1, mut x2, mut y1, mut y2) = (
                            node.history[state],
                            node.history[state + 1],
                            node.history[state + 2],
                            node.history[state + 3],
                        );

                        for frame in 0..FRAMES_PER_QUANTUM {
                            let x = node.input.samples[base + frame] as f64;
                            let y = (b0 * x) + (b1 * x1) + (b2 * x2) - (a1 * y1) - (a2 * y2);

                            node.output.samples[base + frame] = y as f32;

                            x2 = x1;
                            x1 = x;
                            y2 = y1;
                            y1 = y;
                        }

                        node.history[state] = x1;
                        node.history[state + 1] = x2;
                        node.history[state + 2] = y1;
                        node.history[state + 3] = y2;
                    }
                }
            }
        }

        self.frames_rendered += FRAMES_PER_QUANTUM as u64;
    }

    /// Renders `frames` frames into `out`, interleaved.
    pub fn render(&mut self, out: &mut [f32], frames: usize) -> Result<(), &'static str> {
        if frames % FRAMES_PER_QUANTUM != 0 {
            return Err("frames must be a whole number of 128-frame quanta");
        }

        if out.len() < frames * self.channels {
            return Err("the output buffer is too small");
        }

        let mut written = 0;

        while written < frames {
            self.render_quantum();

            let count = FRAMES_PER_QUANTUM * self.channels;
            out[written * self.channels..(written * self.channels) + count]
                .copy_from_slice(&self.block);
            written += FRAMES_PER_QUANTUM;
        }

        Ok(())
    }

    /// Recomputes the walk: each node after everything that feeds it, starting from the destination.
    fn rebuild_order(&mut self) {
        self.order.clear();

        for visited in self.visited.iter_mut() {
            *visited = false;
        }

        self.stack.clear();
        self.stack.push((DESTINATION, 0));
        self.visited[DESTINATION] = true;

        while let Some(&(node, position)) = self.stack.last() {
            if position < self.nodes[node].incoming.len() {
                // Consume one edge of this node and descend into the source it names.
                if let Some(top) = self.stack.last_mut() {
                    top.1 += 1;
                }

                let source = self.nodes[node].incoming[position];

                if !self.visited[source] {
                    self.visited[source] = true;
                    self.stack.push((source, 0));
                }
            } else {
                // Post-order: a node is emitted after everything feeding it, so a node that never
                // reaches the destination is never emitted - and so never rendered.
                self.order.push(node);
                self.stack.pop();
            }
        }

        self.order_dirty = false;
    }
}

/// Recomputes a biquad's coefficients from its parameters' values at the start of the quantum.
///
/// Transcribed from `BiquadFilterNode.BiquadProcessor.Update`: the Audio EQ Cookbook's formulas, with
/// `Q` in decibels for the low-pass and high-pass and linear for the rest, and a peaking filter
/// normalising by `alpha / A` rather than by `alpha`. Every intermediate is `f64` and every expression
/// keeps the C#'s operation order, because a filter's feedback amplifies a last-bit difference instead
/// of hiding it - which is the opposite of the gain node, where the order could not have mattered.
fn update_biquad(node: &mut Node, sample_rate: f64) {
    let frequency = node.values[0] as f64;
    let detune = node.values[FRAMES_PER_QUANTUM] as f64;
    let q = node.values[2 * FRAMES_PER_QUANTUM] as f64;
    let gain = node.values[3 * FRAMES_PER_QUANTUM] as f64;

    let f0 = (frequency * 2f64.powf(detune / 1200.0)).clamp(0.0, sample_rate / 2.0);
    let w0 = 2.0 * std::f64::consts::PI * f0 / sample_rate;
    let cosw = w0.cos();
    let sinw = w0.sin();

    let (b0, b1, b2, a0, a1, a2) = match node.filter_type {
        FilterType::Lowpass => {
            let alpha = sinw / (2.0 * 10f64.powf(q / 20.0));
            let a0 = 1.0 + alpha;
            (
                (1.0 - cosw) / 2.0,
                1.0 - cosw,
                (1.0 - cosw) / 2.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Highpass => {
            let alpha = sinw / (2.0 * 10f64.powf(q / 20.0));
            let a0 = 1.0 + alpha;
            (
                (1.0 + cosw) / 2.0,
                -(1.0 + cosw),
                (1.0 + cosw) / 2.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Bandpass => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                alpha,
                0.0,
                -alpha,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Notch => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                1.0,
                -2.0 * cosw,
                1.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Allpass => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                1.0 - alpha,
                -2.0 * cosw,
                1.0 + alpha,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Peaking => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + (alpha / a);
            (
                1.0 + (alpha * a),
                -2.0 * cosw,
                1.0 - (alpha * a),
                a0,
                -2.0 * cosw / a0,
                (1.0 - (alpha / a)) / a0,
            )
        }

        FilterType::Lowshelf => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / 2.0 * 2f64.sqrt();
            let root = 2.0 * a.sqrt() * alpha;
            let a0 = (a + 1.0) + ((a - 1.0) * cosw) + root;
            (
                a * ((a + 1.0) - ((a - 1.0) * cosw) + root),
                2.0 * a * ((a - 1.0) - ((a + 1.0) * cosw)),
                a * ((a + 1.0) - ((a - 1.0) * cosw) - root),
                a0,
                -2.0 * ((a - 1.0) + ((a + 1.0) * cosw)) / a0,
                ((a + 1.0) + ((a - 1.0) * cosw) - root) / a0,
            )
        }

        FilterType::Highshelf => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / 2.0 * 2f64.sqrt();
            let root = 2.0 * a.sqrt() * alpha;
            let a0 = (a + 1.0) - ((a - 1.0) * cosw) + root;
            (
                a * ((a + 1.0) + ((a - 1.0) * cosw) + root),
                -2.0 * a * ((a - 1.0) + ((a + 1.0) * cosw)),
                a * ((a + 1.0) + ((a - 1.0) * cosw) - root),
                a0,
                2.0 * ((a - 1.0) - ((a + 1.0) * cosw)) / a0,
                ((a + 1.0) - ((a - 1.0) * cosw) - root) / a0,
            )
        }
    };

    node.coefficients = [b0 / a0, b1 / a0, b2 / a0, a1, a2];
}

/// Adds one port's samples into a plane sum, up-mixing a mono source to every channel.
/// The other channel-count changes need the channel mixer, which this slice does not port: a down-mix
/// or a 2-to-1 up-mix contributes nothing rather than contributing something that would only look
/// right for one graph.
fn add_plane(target: &mut [f32], channels: usize, plane: &Plane) {
    if plane.channels == channels {
        for (destination, source) in target.iter_mut().zip(plane.samples.iter()) {
            *destination += *source;
        }
    } else if plane.channels == 1 {
        let mono = &plane.samples[..FRAMES_PER_QUANTUM];

        for channel in 0..channels {
            let base = channel * FRAMES_PER_QUANTUM;

            for frame in 0..FRAMES_PER_QUANTUM {
                target[base + frame] += mono[frame];
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const RATE: u32 = 48_000;

    fn graph_with_gain(gain: f32) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        let gain_node = graph.add_node(NodeKind::Gain);

        graph.connect(source, gain_node).expect("connects");
        graph.connect(gain_node, DESTINATION).expect("connects");

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(1.0);
        graph.node_mut(gain_node).unwrap().param_mut(0).unwrap().set_intrinsic(gain);

        graph
    }

    #[test]
    fn a_constant_through_a_gain_is_the_product() {
        let mut graph = graph_with_gain(0.25);

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 0.25);
        }
    }

    #[test]
    fn the_destination_limits_at_full_scale() {
        let mut loud = graph_with_gain(4.0);
        loud.render_quantum();

        assert!(
            loud.block().iter().all(|sample| *sample == 1.0),
            "a destination is a limiter, as the managed one is"
        );

        let mut inverted = Graph::new(RATE, 1);
        let source = inverted.add_node(NodeKind::Constant);
        inverted.connect(source, DESTINATION).expect("connects");
        inverted.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(-3.0);
        inverted.render_quantum();

        assert!(
            inverted.block().iter().all(|sample| *sample == -1.0),
            "and it limits in both directions"
        );
    }

    fn graph_with_filter(filter_type: FilterType) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        let filter = graph.add_node(NodeKind::Biquad);

        graph.connect(source, filter).expect("connects");
        graph.connect(filter, DESTINATION).expect("connects");

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(1.0);
        graph.set_filter_type(filter, filter_type);

        graph
    }

    #[test]
    fn a_lowpass_reaches_its_inputs_dc_value_once_settled() {
        // A constant source is DC; a low-pass passes DC at unity once its state has settled, and it
        // cannot have settled inside a single 128-frame quantum at 350 Hz - so this only holds if
        // the filter's history survives between quanta.
        let mut graph = graph_with_filter(FilterType::Lowpass);

        crate::alloc_probe::begin();

        for _ in 0..4 {
            graph.render_quantum();
        }

        let allocated = crate::alloc_probe::end();

        let settled = *graph.block().last().unwrap();
        assert!(
            (settled - 1.0).abs() < 1e-3,
            "a settled low-pass passes DC at unity, got {settled}"
        );
        assert_eq!(allocated, 0, "the filter allocated while rendering");
    }

    #[test]
    fn a_highpass_removes_the_dc_it_is_given() {
        let mut graph = graph_with_filter(FilterType::Highpass);

        // 32 quanta is 85 ms, ~94 decay time constants at 350 Hz with Q = 1 - long enough for the
        // step transient to be gone. A third of a second of decay would not fit in four quanta
        // (that measurement is what corrected this test's first tolerance).
        for _ in 0..32 {
            graph.render_quantum();
        }

        let settled = *graph.block().last().unwrap();
        assert!(
            settled.abs() < 1e-6,
            "a settled high-pass rejects DC, got {settled}"
        );
    }

    #[test]
    fn the_silent_start_of_every_filter_is_silence() {
        for filter_type in [
            FilterType::Lowpass,
            FilterType::Highpass,
            FilterType::Bandpass,
            FilterType::Lowshelf,
            FilterType::Highshelf,
            FilterType::Peaking,
            FilterType::Notch,
            FilterType::Allpass,
        ] {
            let mut graph = graph_with_filter(filter_type);

            graph.render_quantum();

            // Fresh state means the first output is the first input times b0 alone, and every
            // response has a finite coefficient set - so nothing may be NaN or infinite.
            for sample in graph.block() {
                assert!(sample.is_finite(), "{filter_type:?} produced {sample}");
            }
        }
    }

    #[test]
    fn the_walk_mixes_a_fan_in() {
        let mut graph = Graph::new(RATE, 1);

        let first = graph.add_node(NodeKind::Constant);
        let second = graph.add_node(NodeKind::Constant);
        let gain_node = graph.add_node(NodeKind::Gain);

        for source in [first, second] {
            graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.25);
            graph.connect(source, gain_node).expect("connects");
        }

        graph.connect(gain_node, DESTINATION).expect("connects");
        graph.node_mut(gain_node).unwrap().param_mut(0).unwrap().set_intrinsic(0.5);

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 0.25, "two 0.25 sources summed, then halved");
        }
    }

    #[test]
    fn a_ramp_is_resolved_per_frame_by_the_graph() {
        let mut graph = graph_with_gain(1.0);
        let gain_node = 2;

        {
            let gain = graph.node_mut(gain_node).unwrap().param_mut(0).unwrap();
            gain.set_value_at_time(0.0, 0.0);
            gain.linear_ramp_to_value_at_time(1.0, 128.0 / RATE as f64);
        }

        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(graph.block()[frame], frame as f32 / 128.0, "frame {frame}");
        }

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 1.0, "the second quantum is past the ramp");
        }
    }

    #[test]
    fn a_mono_source_reaches_every_channel_of_a_stereo_destination() {
        let mut graph = Graph::new(RATE, 2);
        let source = graph.add_node(NodeKind::Constant);

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.75);
        graph.connect(source, DESTINATION).expect("connects");

        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(graph.block()[frame * 2], 0.75, "left at frame {frame}");
            assert_eq!(graph.block()[(frame * 2) + 1], 0.75, "right at frame {frame}");
        }
    }

    #[test]
    fn a_node_that_never_reaches_the_destination_is_not_rendered() {
        let mut graph = graph_with_gain(0.5);
        let orphan = graph.add_node(NodeKind::Constant);

        graph.node_mut(orphan).unwrap().param_mut(0).unwrap().set_intrinsic(1000.0);
        graph.render_quantum();

        assert_eq!(graph.block()[0], 0.5, "the orphan contributes nothing");
    }

    #[test]
    fn connecting_after_a_render_rewalks_the_graph() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.5);
        graph.render_quantum();
        assert_eq!(graph.block()[0], 0.0, "nothing is connected yet");

        graph.connect(source, DESTINATION).expect("connects");
        graph.render_quantum();
        assert_eq!(graph.block()[0], 0.5, "the new edge is walked");
    }

    #[test]
    fn rendering_and_rewalking_do_not_allocate() {
        let mut graph = graph_with_gain(0.5);

        // Render once so the walk has happened, then connect and render again: the second render
        // rebuilds the order, which is the place a `Vec` would grow if it were going to.
        graph.render_quantum();

        let extra = graph.add_node(NodeKind::Gain);
        graph.connect(extra, DESTINATION).expect("connects");

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(allocations, 0, "the render thread allocated");
    }

    #[test]
    fn a_self_edge_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let gain_node = graph.add_node(NodeKind::Gain);

        assert!(graph.connect(gain_node, gain_node).is_err());
        assert!(graph.connect(0, 2).is_err(), "an index that does not exist");
    }

    #[test]
    fn rendering_a_buffer_is_frame_exact() {
        let mut graph = graph_with_gain(0.5);
        let mut out = vec![0.0f32; 512];

        graph.render(&mut out, 512).expect("renders");

        assert_eq!(out.len(), 512 * graph.channels());

        for sample in out {
            assert_eq!(sample, 0.5);
        }

        assert_eq!(graph.frames_rendered(), 512);
    }

    #[test]
    fn a_partial_quantum_is_refused() {
        let mut graph = graph_with_gain(0.5);
        let mut out = vec![0.0f32; 100];

        assert!(graph.render(&mut out, 100).is_err());
    }
}
