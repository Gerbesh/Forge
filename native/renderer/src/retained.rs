// The last direct world texture can be sampled again when every input is
// unchanged. Window compositing, live overlays and presentation still run.
// Compare bytes instead of a hash: a collision must never hide an edit.
#[derive(Default)]
pub(super) struct RetainedWorld {
    valid: bool,
    state: [u64; 5],
    inputs: [Vec<u8>; 10],
}

impl RetainedWorld {
    pub fn invalidate(&mut self) {
        self.valid = false;
    }

    pub fn matches(&mut self, state: [u64; 5], inputs: [&[u8]; 10]) -> bool {
        let was_valid = std::mem::take(&mut self.valid);
        let mut unchanged = was_valid && self.state == state;
        for (prior, next) in self.inputs.iter_mut().zip(inputs) {
            if prior.as_slice() != next {
                prior.clear();
                prior.extend_from_slice(next);
                unchanged = false;
            }
        }
        self.state = state;
        unchanged
    }

    // Only commit after submission. A failed render can never become a hit.
    pub fn commit(&mut self) {
        self.valid = true;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn compares_ranges_poses_stream_and_uniforms() {
        let mut last = RetainedWorld::default();
        let data = [
            b"a".as_slice(),
            b"b",
            b"c",
            b"d",
            b"e",
            b"f",
            b"g",
            b"h",
            b"i",
            b"j",
        ];
        let key = [1; 5];
        assert!(!last.matches(key, data));
        assert!(!last.matches(key, data));
        last.commit();
        assert!(last.matches(key, data));
        for n in 0..data.len() {
            let mut changed = data;
            changed[n] = b"x";
            last.commit();
            assert!(!last.matches(key, changed));
            last.commit();
            assert!(!last.matches(key, data));
        }
        last.commit();
        assert!(!last.matches([2; 5], data));
        last.commit();
        last.invalidate();
        assert!(!last.matches([2; 5], data));
    }
}
