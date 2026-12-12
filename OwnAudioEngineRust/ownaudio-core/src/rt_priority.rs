//! Real-time scheduling for the ALSA stream threads.
//!
//! CoreAudio, WASAPI and AAudio run the callback on a thread the OS already favours. On ALSA
//! it is an ordinary thread of ours that any busy process can hold up, and on a bare card there
//! are only two periods before that is heard. cpal's own `realtime` feature is no help here: on
//! Linux it needs libdbus and rtkit, and it leaves `plug` devices out.

/// `SCHED_RR` priority asked for. Above every ordinary thread, below the kernel's IRQ threads
/// (50) and a sound server.
const PRIORITY: libc::c_int = 10;

/// Asks for real-time scheduling on the calling thread, true when it got it.
///
/// Needs `CAP_SYS_NICE` or an rtprio limit (`@audio - rtprio 95` in limits.conf). Without them
/// nothing changes, the stream plays at the normal priority. Call it once per stream thread, it
/// is not free.
pub(crate) fn promote_current_thread() -> bool {
    plays_on_hardware() && request(PRIORITY)
}

/// Whether this process has a sound card open itself. Behind PipeWire or PulseAudio the stream
/// thread waits for a server, and raising it over that server does more harm than good.
fn plays_on_hardware() -> bool {
    let Ok(open) = std::fs::read_dir("/proc/self/fd") else {
        return false;
    };
    open.flatten()
        .filter_map(|fd| std::fs::read_link(fd.path()).ok())
        .any(|target| is_pcm_node(&target.to_string_lossy()))
}

fn is_pcm_node(path: &str) -> bool {
    path.starts_with("/dev/snd/pcm")
}

fn request(priority: libc::c_int) -> bool {
    // SAFETY: sched_param is plain data, all zeroes is a valid value on glibc and musl alike.
    let mut param: libc::sched_param = unsafe { std::mem::zeroed() };
    param.sched_priority = priority;
    // SAFETY: pid 0 is the calling thread, param outlives the call.
    unsafe { libc::sched_setscheduler(0, libc::SCHED_RR | libc::SCHED_RESET_ON_FORK, &param) == 0 }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_pcm_counts_as_hardware() {
        assert!(is_pcm_node("/dev/snd/pcmC0D0p"));
        assert!(!is_pcm_node("/dev/snd/controlC0"));
        assert!(!is_pcm_node("socket:[1234]"));
    }

    /// Depends on the machine whether it is granted, so it only has to tell the truth.
    #[test]
    fn request_reports_what_it_got() {
        std::thread::spawn(|| {
            let granted = request(PRIORITY);
            // SAFETY: pid 0 is the calling thread.
            let policy = unsafe { libc::sched_getscheduler(0) } & !libc::SCHED_RESET_ON_FORK;
            assert_eq!(granted, policy == libc::SCHED_RR);
        })
        .join()
        .unwrap();
    }
}
