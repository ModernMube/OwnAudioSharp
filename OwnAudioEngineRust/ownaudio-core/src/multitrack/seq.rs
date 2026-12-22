//! Reading several atomics as one value.

use std::sync::atomic::{fence, AtomicU32, Ordering};

/// How often a read that got in the way of a write is tried again. The write is a few dozen
/// stores, so one retry is already generous; the cap keeps the audio thread from waiting.
const READ_ATTEMPTS: usize = 8;

/// A seqlock's version counter, odd while a write is on. The values it guards stay with the
/// owner. One writer at a time, or the parity goes wrong.
pub(crate) struct Seq(AtomicU32);

impl Seq {
    pub(crate) const fn new() -> Self {
        Self(AtomicU32::new(0))
    }

    /// Runs `edit` as one step, as far as [`Seq::read`] can tell.
    pub(crate) fn write(&self, edit: impl FnOnce()) {
        self.0.fetch_add(1, Ordering::Relaxed);
        // Nothing `edit` stores may show up before the odd version does.
        fence(Ordering::Release);
        edit();
        self.0.fetch_add(1, Ordering::Release);
    }

    /// What `load` read with no write in between, or `None` if there was always one.
    #[inline]
    pub(crate) fn read<T>(&self, load: impl Fn() -> T) -> Option<T> {
        for _ in 0..READ_ATTEMPTS {
            let before = self.0.load(Ordering::Acquire);
            if before & 1 != 0 {
                continue;
            }
            let value = load();
            fence(Ordering::Acquire);
            if self.0.load(Ordering::Relaxed) == before {
                return Some(value);
            }
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_read_in_the_middle_of_a_write_gives_up() {
        let seq = Seq::new();
        assert_eq!(seq.read(|| 1), Some(1));
        seq.write(|| assert_eq!(seq.read(|| 2), None));
        assert_eq!(seq.read(|| 3), Some(3));
    }
}
