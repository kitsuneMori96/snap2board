package io.kitsune.snap2board

import android.os.SystemClock

/**
 * 相册新图早读诊断：全部按 MediaStore pick id 关联，只写结构化日志。
 * 早期样本只以摘要/末尾签名的形式存在内存与日志里，不落盘、不进入上传索引。
 */
object MediaReadDiag {
    private data class State(
        val discoveredAtMs: Long,
        var firstReadableAtMs: Long? = null,
        var firstReadableStatBytes: Long? = null,
        var earlySampleBytes: Long? = null,
        var earlyShaPrefix: String? = null,
        var earlyTail: String? = null,
        var lastChangeAtMs: Long? = null,
        var lastSizeChangeFrom: Long? = null,
        var lastSizeChangeTo: Long? = null,
        var stableLastObservedSize: Long? = null,
        var lastRejectedObservedBytes: Long? = null
    )

    private val lock = Any()
    private val states = mutableMapOf<Long, State>()

    fun onDiscovered(pick: MediaPick, elapsedMs: Long = SystemClock.elapsedRealtime()) {
        val first = synchronized(lock) {
            if (states.containsKey(pick.id)) false else {
                states[pick.id] = State(elapsedMs)
                true
            }
        }
        if (first) {
            HubLog.log(
                "diag stage=discover pick=${pick.id} seen_ms=$elapsedMs " +
                    "meta_bytes=${pick.size} mime=${pick.mime}"
            )
        }
    }

    fun shouldSampleEarly(pickId: Long): Boolean = synchronized(lock) {
        states[pickId]?.firstReadableAtMs == null
    }

    fun recordEarlyReadable(
        pick: MediaPick,
        readableAtMs: Long,
        statBytes: Long,
        sample: FileDigest?
    ) {
        val recorded = synchronized(lock) {
            val state = states.getOrPut(pick.id) { State(readableAtMs) }
            if (state.firstReadableAtMs != null) return
            state.firstReadableAtMs = readableAtMs
            state.firstReadableStatBytes = statBytes
            state.earlySampleBytes = sample?.size
            state.earlyShaPrefix = sample?.sha256?.take(12)
            state.earlyTail = sample?.tailSignature
            true
        }
        if (!recorded) return
        HubLog.log(
            "perf stage=first_readable pick=${pick.id} ms=$readableAtMs bytes=$statBytes"
        )
        HubLog.log(
            "diag stage=early_read pick=${pick.id} readable_ms=$readableAtMs " +
                "stat_bytes=$statBytes sample_bytes=${sample?.size ?: -1L} " +
                "sample_sha256=${sample?.sha256?.take(12) ?: "-"} sample_tail=${sample?.tailSignature ?: "-"}"
        )
    }

    fun baselineSize(pickId: Long): Long? = synchronized(lock) {
        val state = states[pickId]
        state?.stableLastObservedSize ?: state?.firstReadableStatBytes
    }

    fun beginCapture(pick: MediaPick) {
        synchronized(lock) {
            states[pick.id]?.lastRejectedObservedBytes = null
        }
    }

    fun onStableWait(pick: MediaPick, outcome: MediaPicks.StableWaitOutcome) {
        val (lastChangeAt, changeFrom, changeTo) = synchronized(lock) {
            val state = states.getOrPut(pick.id) { State(outcome.startedAtMs) }
            if (outcome.lastChangeAtMs != null) {
                state.lastChangeAtMs = outcome.lastChangeAtMs
                state.lastSizeChangeFrom = outcome.changeFrom
                state.lastSizeChangeTo = outcome.changeTo
            }
            if (outcome.lastSize != null) {
                state.stableLastObservedSize = outcome.lastSize
            }
            Triple(state.lastChangeAtMs, state.lastSizeChangeFrom, state.lastSizeChangeTo)
        }
        HubLog.log(
            "diag stage=stable_wait pick=${pick.id} outcome=${if (outcome.size != null) "released" else "timeout"} " +
                "started_ms=${outcome.startedAtMs} baseline_bytes=${outcome.baselineSize ?: -1L} " +
                "last_change_ms=${lastChangeAt ?: -1L} attempt_change_ms=${outcome.lastChangeAtMs ?: -1L} " +
                "release_ms=${outcome.releasedAtMs ?: -1L} " +
                "settled_bytes=${outcome.size ?: -1L} samples=${outcome.samples} " +
                "observed_last_bytes=${outcome.lastSize ?: -1L} " +
                "change_from=${changeFrom ?: -1L} change_to=${changeTo ?: -1L}"
        )
    }

    /**
     * failureCount 是累计失败次数（含本次），语义与 MediaWatcher 的 attempts 计数一致。
     * referenceBytes 是对照基准（MediaStore 元数据或稳定等待放行长度），observedBytes 是当次实际观测值；
     * length_changed 只表示拍摄期间长度可以变化，不等于失败原因。
     */
    fun onRetry(
        pick: MediaPick,
        failureCount: Int,
        maxAttempts: Int,
        willRetry: Boolean,
        reason: String,
        referenceBytes: Long,
        observedBytes: Long? = null
    ) {
        val lengthChanged = when {
            observedBytes == null -> -1
            observedBytes != referenceBytes -> 1
            else -> 0
        }
        HubLog.log(
            "diag stage=retry pick=${pick.id} failure_count=$failureCount max_attempts=$maxAttempts " +
                "will_retry=$willRetry reason=$reason reference_bytes=$referenceBytes " +
                "observed_bytes=${observedBytes ?: -1L} length_changed=$lengthChanged"
        )
    }

    fun onCaptureRejected(
        pick: MediaPick,
        reason: String,
        referenceBytes: Long,
        observedBytes: Long? = null
    ) {
        if (observedBytes != null) {
            synchronized(lock) {
                val state = states.getOrPut(pick.id) { State(SystemClock.elapsedRealtime()) }
                state.lastRejectedObservedBytes = observedBytes
            }
        }
        val lengthChanged = when {
            observedBytes == null -> -1
            observedBytes != referenceBytes -> 1
            else -> 0
        }
        HubLog.log(
            "diag stage=capture_recheck pick=${pick.id} reason=$reason " +
                "reference_bytes=$referenceBytes observed_bytes=${observedBytes ?: -1L} " +
                "length_changed=$lengthChanged"
        )
    }

    fun observedBytesOnReject(pickId: Long): Long? = synchronized(lock) {
        states[pickId]?.lastRejectedObservedBytes
    }

    fun onAccepted(pick: MediaPick, original: FileDigest?, accepted: FileDigest?) {
        val elapsed = SystemClock.elapsedRealtime()
        val state = synchronized(lock) { states.remove(pick.id) }
        val earlyMatch = if (original != null && state?.earlySampleBytes != null) {
            if (state.earlySampleBytes == original.size &&
                state.earlyShaPrefix == original.sha256.take(12) &&
                state.earlyTail == original.tailSignature
            ) 1 else 0
        } else -1
        val lengthChanged = if (original != null && state?.firstReadableStatBytes != null) {
            if (state.firstReadableStatBytes != original.size) 1 else 0
        } else -1
        HubLog.log(
            "diag stage=accepted pick=${pick.id} accepted_ms=$elapsed " +
                "seen_ms=${state?.discoveredAtMs ?: -1L} " +
                "readable_ms=${state?.firstReadableAtMs ?: -1L} " +
                "last_change_ms=${state?.lastChangeAtMs ?: -1L} " +
                "early_stat_bytes=${state?.firstReadableStatBytes ?: -1L} " +
                "early_sample_bytes=${state?.earlySampleBytes ?: -1L} " +
                "early_sha256=${state?.earlyShaPrefix ?: "-"} early_tail=${state?.earlyTail ?: "-"} " +
                "original_bytes=${original?.size ?: -1L} original_tail=${original?.tailSignature ?: "-"} " +
                "original_sha256=${original?.sha256?.take(12) ?: "-"} " +
                "accepted_bytes=${accepted?.size ?: -1L} accepted_tail=${accepted?.tailSignature ?: "-"} " +
                "accepted_sha256=${accepted?.sha256?.take(12) ?: "-"} " +
                "early_match=$earlyMatch length_changed=$lengthChanged"
        )
    }

    fun onSkipped(pick: MediaPick, reason: String) {
        synchronized(lock) { states.remove(pick.id) }
        HubLog.log("diag stage=skipped pick=${pick.id} reason=$reason")
    }

    /** 暂时不可读不算终态：保留首次发现时刻，下次水位前重试时仍能沿用同一条时间线。 */
    fun onUnreadable(pick: MediaPick, reason: String) {
        HubLog.log("diag stage=unreadable pick=${pick.id} reason=$reason")
    }

    fun onAbandoned(pick: MediaPick, reason: String, failures: Int) {
        synchronized(lock) { states.remove(pick.id) }
        HubLog.log("diag stage=abandoned pick=${pick.id} reason=$reason failures=$failures")
    }
}
