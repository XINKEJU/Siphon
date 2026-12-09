import Foundation

// Regression tests for the per-task token-bucket throttler (TaskThrottler) and the
// global SpeedLimitController fold. Verifies: unlimited is a no-op, a cap actually
// delays, and hot-updating the limit mid-flight takes effect.

var failures = 0
func check(_ cond: Bool, _ msg: String, _ detail: String = "") {
    if cond { print("  ok  \(msg)") }
    else { failures += 1; print("  FAIL \(msg)\(detail.isEmpty ? "" : "  [\(detail)]")") }
}

@main struct Run {
    static func main() async {
        // 1. Unlimited throttle is a no-op (returns without sleeping).
        let un = TaskThrottler()
        let t0 = Date()
        await un.consume(1_000_000)
        check(Date().timeIntervalSince(t0) < 0.05, "unlimited throttle is a no-op")

        // 2. A 1 MB/s cap delays a 512 KB draw by roughly half a second.
        let capped = TaskThrottler()
        capped.setLimit(1_000_000)
        let t1 = Date()
        await capped.consume(512_000)
        let elapsed = Date().timeIntervalSince(t1)
        check(elapsed >= 0.3 && elapsed < 2.0, "1 MB/s cap delays 512 KB draw ~0.5s",
              "elapsed=\(elapsed)")

        // 3. Hot-update: raising the limit to unlimited stops further delays.
        capped.setLimit(nil)
        let t2 = Date()
        await capped.consume(512_000)
        check(Date().timeIntervalSince(t2) < 0.05, "clearing the limit releases immediately")

        // 4. Global limiter: nil = unlimited, then a cap delays.
        SpeedLimitController.shared.setLimit(nil)
        let t3 = Date()
        await SpeedLimitController.shared.consume(1_000_000)
        check(Date().timeIntervalSince(t3) < 0.05, "global nil is a no-op")

        SpeedLimitController.shared.setLimit(1_000_000)
        // setLimit pre-fills one second's worth of tokens; drain it first so the
        // next draw must actually wait for refill.
        await SpeedLimitController.shared.consume(1_000_000)
        let t4 = Date()
        await SpeedLimitController.shared.consume(512_000)
        let g = Date().timeIntervalSince(t4)
        check(g >= 0.3 && g < 2.0, "global 1 MB/s cap delays 512 KB ~0.5s", "elapsed=\(g)")
        SpeedLimitController.shared.setLimit(nil)

        // 5. Per-task buckets: the mounted-NFS copy spends tokens per 1 MiB chunk,
        //    so a cap must actually delay and a hot update must take effect
        //    without restarting the copy; one task's cap must not slow another.
        let a = UUID(), b = UUID()
        PerTaskSpeedLimitController.shared.setLimit(a, 1_000_000)
        await PerTaskSpeedLimitController.shared.consume(a, 1_000_000) // drain the prefill
        let t5 = Date()
        await PerTaskSpeedLimitController.shared.consume(a, 512_000)
        let pa = Date().timeIntervalSince(t5)
        check(pa >= 0.3 && pa < 2.0, "per-task 1 MB/s cap delays 512 KB ~0.5s", "elapsed=\(pa)")

        let t6 = Date()
        await PerTaskSpeedLimitController.shared.consume(b, 512_000)
        check(Date().timeIntervalSince(t6) < 0.05, "one task's cap does not throttle another")

        PerTaskSpeedLimitController.shared.setLimit(a, nil)
        let t7 = Date()
        await PerTaskSpeedLimitController.shared.consume(a, 512_000)
        check(Date().timeIntervalSince(t7) < 0.05, "clearing a task cap releases immediately")
        PerTaskSpeedLimitController.shared.remove(a)
        PerTaskSpeedLimitController.shared.remove(b)
        let t8 = Date()
        await PerTaskSpeedLimitController.shared.consume(a, 512_000)
        check(Date().timeIntervalSince(t8) < 0.05, "removed task bucket is a no-op")

        // 6. Regression: the refill accrued *while sleeping* must not be granted
        //    again on the next call. Two back-to-back 512 KB draws under a 1 MB/s
        //    cap must cost ~1.0 s in total. The old code zeroed `tokens` but left
        //    `lastRefill` at the pre-sleep instant, so the second draw found a
        //    full bucket and returned immediately — ~0.5 s total, i.e. the cap
        //    admitted 2x the configured rate.
        let reg = TaskThrottler()
        reg.setLimit(1_000_000)
        let t9 = Date()
        await reg.consume(512_000)
        await reg.consume(512_000)
        let el9 = Date().timeIntervalSince(t9)
        check(el9 >= 0.8 && el9 < 1.8,
              "per-task: two 512 KB draws under 1 MB/s cost ~1.0s (2x bug gave ~0.5s)",
              "elapsed=\(el9)")

        // 7. Same regression for the global limiter.
        SpeedLimitController.shared.setLimit(1_000_000)
        await SpeedLimitController.shared.consume(1_000_000) // drain the prefill
        let t10 = Date()
        await SpeedLimitController.shared.consume(512_000)
        await SpeedLimitController.shared.consume(512_000)
        let el10 = Date().timeIntervalSince(t10)
        check(el10 >= 0.8 && el10 < 1.8,
              "global: two 512 KB draws under 1 MB/s cost ~1.0s (2x bug gave ~0.5s)",
              "elapsed=\(el10)")
        SpeedLimitController.shared.setLimit(nil)

        if failures == 0 { print("THROTTLER TESTS PASSED") }
        else { print("THROTTLER TESTS FAILED: \(failures)"); exit(1) }
    }
}
