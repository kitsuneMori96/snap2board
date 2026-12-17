package io.kitsune.snap2board

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.FileObserver
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.MediaStore
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * MediaStore 观察者。只用 _id 水位判断"新图片"，首次启动把水位顶到当前最大值，
 * 避免把历史相册一次性灌给电脑。
 */
class MediaWatcher(
    private val context: Context,
    private val prefs: Prefs,
    private val sampleOriginals: Boolean,
    private val onPick: (MediaPick, MediaSnapshot?) -> Boolean
) {
    private val lock = Any()
    private var observer: ContentObserver? = null
    private var directoryObserver: FileObserver? = null
    private var scheduler: ScheduledExecutorService? = null
    private var pending: ScheduledFuture<*>? = null
    private var retryScheduled = false
    private var scheduledTicket: Any? = null
    @Volatile private var started = false
    private val attempts = mutableMapOf<Long, Int>()
    private val resolved = mutableSetOf<Long>()
    private val acceptedIds = LinkedHashMap<Long, Long>()
    private val sameShotEnqueued = LinkedHashMap<String, Long>()

    fun start() {
        synchronized(lock) {
            if (started) return
            if (!hasMediaPermission()) {
                HubLog.log("自动监听未启动：缺少相册读取权限")
                return
            }
            if (prefs.mediaCheckpoint == null) {
                val legacy = prefs.legacyMediaWatermark
                val checkpoint = if (legacy >= 0) {
                    MediaPicks.latestCheckpoint(context, legacy)
                } else {
                    MediaPicks.latestCheckpoint(context)
                } ?: MediaCheckpoint(0L, 0L)
                prefs.setMediaCheckpoint(checkpoint)
                HubLog.log(
                    "初始化复合检查点：date_added=${checkpoint.dateAddedSec} id=${checkpoint.id}，历史图片不上传"
                )
            }
            scheduler = Executors.newSingleThreadScheduledExecutor { runnable ->
                Thread(runnable, "s2b-watch").apply { isDaemon = true }
            }
            val contentObserver = object : ContentObserver(Handler(Looper.getMainLooper())) {
                override fun onChange(selfChange: Boolean) = onMediaStoreChanged()
                override fun onChange(selfChange: Boolean, uri: Uri?) = onMediaStoreChanged()
            }
            observer = contentObserver
            context.contentResolver.registerContentObserver(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, contentObserver
            )
            val dcim = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DCIM)
            directoryObserver = object : FileObserver(
                dcim,
                CLOSE_WRITE or MOVED_TO or CREATE
            ) {
                override fun onEvent(event: Int, path: String?) {
                    HubLog.log(
                        "perf stage=dcim_event event=$event elapsed=${SystemClock.elapsedRealtime()} " +
                            "at=${System.currentTimeMillis()} name=${path ?: "-"}"
                    )
                    scheduleDrain()
                }
            }.also { it.startWatching() }
            started = true
            val checkpoint = prefs.mediaCheckpoint ?: MediaCheckpoint(0L, 0L)
            HubLog.log(
                "自动监听已开启，检查点 date_added=${checkpoint.dateAddedSec} id=${checkpoint.id}"
            )
            scheduleDrain()
        }
    }

    fun stop() {
        synchronized(lock) {
            if (!started) return
            started = false
            pending?.cancel(false)
            pending = null
            scheduledTicket = null
            observer?.let { context.contentResolver.unregisterContentObserver(it) }
            observer = null
            directoryObserver?.stopWatching()
            directoryObserver = null
            scheduler?.shutdown()
            scheduler = null
            HubLog.log("自动监听已停止")
        }
    }

    private fun onMediaStoreChanged() {
        HubLog.log("perf stage=mediastore_change elapsed=${SystemClock.elapsedRealtime()} at=${System.currentTimeMillis()}")
        scheduleDrain()
    }

    private fun scheduleDrain() {
        synchronized(lock) {
            if (!started) return
            if (pending != null && !retryScheduled) return
            scheduleLocked(0L, retry = false)
        }
    }

    private fun scheduleLocked(delayMs: Long, retry: Boolean) {
        val ticket = Any()
        scheduledTicket = ticket
        pending?.cancel(false)
        retryScheduled = retry
        pending = scheduler?.schedule({
            val run = synchronized(lock) {
                if (!started || scheduledTicket !== ticket) false else {
                    pending = null
                    true
                }
            }
            if (run) drain()
        }, delayMs, TimeUnit.MILLISECONDS)
    }

    /** 未就绪项用短重试；同一时刻只保留一个待执行任务。 */
    private fun scheduleRetrySoon() {
        synchronized(lock) {
            if (!started) return
            scheduleLocked(SNAPSHOT_RETRY_MS, retry = true)
        }
    }

    private fun isResolved(id: Long): Boolean = synchronized(lock) { resolved.contains(id) }

    private fun markResolved(id: Long) {
        synchronized(lock) {
            resolved.add(id)
            attempts.remove(id)
        }
    }

    private fun clearResolved() {
        synchronized(lock) { resolved.clear() }
    }

    private fun isAccepted(id: Long): Boolean = prefs.hasAcceptedMediaId(id) || synchronized(lock) {
        pruneAcceptedLocked()
        acceptedIds.containsKey(id)
    }

    private fun markAccepted(id: Long) {
        prefs.markAcceptedMediaId(id)
        synchronized(lock) {
            acceptedIds.remove(id)
            acceptedIds[id] = SystemClock.elapsedRealtime()
            pruneAcceptedLocked()
        }
    }

    private fun pruneAcceptedLocked() {
        val now = SystemClock.elapsedRealtime()
        val iterator = acceptedIds.entries.iterator()
        while (iterator.hasNext()) {
            if (now - iterator.next().value > ACCEPTED_ID_TTL_MS) iterator.remove()
        }
        while (acceptedIds.size > ACCEPTED_ID_MAX) {
            val oldest = acceptedIds.keys.iterator()
            if (oldest.hasNext()) {
                oldest.next()
                oldest.remove()
            }
        }
    }

    private fun isSameShotEnqueued(key: String): Boolean = synchronized(lock) {
        pruneSameShotLocked()
        sameShotEnqueued.containsKey(key)
    }

    private fun markSameShotEnqueued(key: String) {
        synchronized(lock) {
            sameShotEnqueued.remove(key)
            sameShotEnqueued[key] = SystemClock.elapsedRealtime()
            pruneSameShotLocked()
        }
    }

    private fun pruneSameShotLocked() {
        val now = SystemClock.elapsedRealtime()
        val iterator = sameShotEnqueued.entries.iterator()
        while (iterator.hasNext()) {
            if (now - iterator.next().value > SAME_SHOT_TTL_MS) iterator.remove()
        }
        while (sameShotEnqueued.size > SAME_SHOT_MAX) {
            val oldest = sameShotEnqueued.keys.iterator()
            if (oldest.hasNext()) {
                oldest.next()
                oldest.remove()
            }
        }
    }

    private fun drain() {
        if (!started) return
        try {
            val checkpoint = prefs.mediaCheckpoint ?: return
            val picks = MediaPicks.queryNew(context, checkpoint, LATE_ROW_WINDOW_SEC)
            if (picks.isEmpty()) return
            var queued = 0
            var failed = 0
            var unresolved = false
            for (pick in picks) {
                if (isAccepted(pick.id)) {
                    MediaReadDiag.onSkipped(pick, "media_id_already_accepted")
                    markResolved(pick.id)
                    continue
                }
                if (isResolved(pick.id)) continue
                MediaReadDiag.onDiscovered(pick)
                val key = MediaPicks.sameShotKey(pick)
                fun onFailure(reason: String, observed: Long?) {
                    val tries = (attempts[pick.id] ?: 0) + 1
                    val willRetry = tries < MAX_ATTEMPTS
                    MediaReadDiag.onRetry(pick, tries, MAX_ATTEMPTS, willRetry, reason, pick.size, observed)
                    if (willRetry) {
                        attempts[pick.id] = tries
                        unresolved = true
                        scheduleRetrySoon()
                    } else {
                        attempts.remove(pick.id)
                        failed++
                        MediaReadDiag.onAbandoned(pick, reason, tries)
                        markResolved(pick.id)
                    }
                }
                val readableAt = SystemClock.elapsedRealtime()
                val statBytes = MediaPicks.statSize(context, pick.uri)
                if (statBytes == null) {
                    HubLog.log("${pick.name} 暂不可读，留待下次")
                    MediaReadDiag.onUnreadable(pick, "source_unreadable")
                    onFailure("source_unreadable", null)
                    continue
                }
                if (MediaReadDiag.shouldSampleEarly(pick.id)) {
                    val early = if (sampleOriginals) {
                        runCatching { MediaPicks.sampleInMemory(context.contentResolver, pick.uri) }.getOrNull()
                    } else null
                    MediaReadDiag.recordEarlyReadable(pick, readableAt, statBytes, early)
                }
                if (key != null && isSameShotEnqueued(key)) {
                    HubLog.log("跳过同拍副本: ${pick.name}")
                    MediaReadDiag.onSkipped(pick, "same_shot")
                    markAccepted(pick.id)
                    markResolved(pick.id)
                    continue
                }
                val snapshot = try {
                    MediaPicks.captureSnapshot(context, pick)
                } catch (t: Throwable) {
                    HubLog.log("读取 ${pick.name} 失败: ${t.message}")
                    null
                }
                if (snapshot == null) {
                    HubLog.log("${pick.name} 尚未写完，留待下次")
                    onFailure("snapshot_incomplete", null)
                    continue
                }
                MediaReadDiag.beginCapture(pick)
                val ok = try {
                    onPick(pick.copy(size = snapshot.digest.size), snapshot)
                } catch (t: Throwable) {
                    HubLog.log("处理 ${pick.name} 失败: ${t.message}")
                    MediaReadDiag.onCaptureRejected(pick, "on_pick_exception", snapshot.digest.size)
                    snapshot.discard()
                    onFailure("on_pick_exception", snapshot.digest.size)
                    continue
                }
                if (!ok) {
                    snapshot.discard()
                    onFailure("capture_not_ready", snapshot.digest.size)
                    continue
                }
                attempts.remove(pick.id)
                markAccepted(pick.id)
                if (key != null) markSameShotEnqueued(key)
                markResolved(pick.id)
                queued++
            }
            if (!unresolved) {
                val latest = picks.maxWithOrNull(compareBy<MediaPick> { it.dateAddedSec }.thenBy { it.id })
                if (latest != null) {
                    val next = MediaCheckpoint(latest.dateAddedSec, latest.id)
                    if (next > checkpoint) prefs.setMediaCheckpoint(next)
                }
                clearResolved()
                synchronized(lock) { attempts.keys.removeAll { it <= (latest?.id ?: 0L) } }
            }
            val current = prefs.mediaCheckpoint ?: checkpoint
            HubLog.log(
                "检测到 ${picks.size} 张新图（入队 $queued，失败 $failed），" +
                    "检查点 date_added=${current.dateAddedSec} id=${current.id}"
            )
        } catch (t: Throwable) {
            HubLog.log("自动监听处理异常: ${t.message}")
        }
    }

    private fun keyAlreadyEnqueued(pick: MediaPick): Boolean =
        MediaPicks.sameShotKey(pick)?.let(::isSameShotEnqueued) == true

    private fun hasMediaPermission(): Boolean {
        val permission = if (Build.VERSION.SDK_INT >= 33) {
            Manifest.permission.READ_MEDIA_IMAGES
        } else {
            Manifest.permission.READ_EXTERNAL_STORAGE
        }
        return context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED
    }

    companion object {
        private const val SNAPSHOT_RETRY_MS = 400L
        private const val MAX_ATTEMPTS = 12
        private const val LATE_ROW_WINDOW_SEC = 30L
        private const val ACCEPTED_ID_TTL_MS = 10 * 60 * 1000L
        private const val ACCEPTED_ID_MAX = 256
        private const val SAME_SHOT_TTL_MS = 10 * 60 * 1000L
        private const val SAME_SHOT_MAX = 128
    }
}
