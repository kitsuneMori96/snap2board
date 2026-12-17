package io.kitsune.snap2board

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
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
    private val onPick: (MediaPick) -> Boolean
) {
    private val lock = Any()
    private var observer: ContentObserver? = null
    private var scheduler: ScheduledExecutorService? = null
    private var pending: ScheduledFuture<*>? = null
    private var retryScheduled = false
    private var scheduledTicket: Any? = null
    @Volatile private var started = false
    private val attempts = mutableMapOf<Long, Int>()

    fun start() {
        synchronized(lock) {
            if (started) return
            if (!hasMediaPermission()) {
                HubLog.log("自动监听未启动：缺少相册读取权限")
                return
            }
            if (prefs.mediaWatermark < 0) {
                val max = MediaPicks.maxId(context)
                prefs.mediaWatermark = max
                HubLog.log("首次启动：水位顶到 $max，历史图片不上传")
            }
            scheduler = Executors.newSingleThreadScheduledExecutor { runnable ->
                Thread(runnable, "s2b-watch").apply { isDaemon = true }
            }
            val contentObserver = object : ContentObserver(Handler(Looper.getMainLooper())) {
                override fun onChange(selfChange: Boolean) = scheduleDrain()
                override fun onChange(selfChange: Boolean, uri: Uri?) = scheduleDrain()
            }
            observer = contentObserver
            context.contentResolver.registerContentObserver(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, contentObserver
            )
            started = true
            HubLog.log("自动监听已开启，水位=${prefs.mediaWatermark}")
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
            scheduler?.shutdown()
            scheduler = null
            HubLog.log("自动监听已停止")
        }
    }

    private fun scheduleDrain() {
        synchronized(lock) {
            if (!started) return
            if (pending != null && !retryScheduled) return
            scheduleLocked(DEBOUNCE_MS, retry = false)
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

    /** 相机写完不一定会再发 onChange，自己排一次重试，避免新图一直卡在水位后。 */
    private fun retryLater() {
        synchronized(lock) {
            if (!started) return
            if (pending == null) scheduleLocked(RETRY_MS, retry = true)
        }
    }

    private fun drain() {
        if (!started) return
        try {
            val since = prefs.mediaWatermark
            val picks = MediaPicks.queryNew(context, since)
            if (picks.isEmpty()) return
            var queued = 0
            var failed = 0
            var blocked = false
            for (pick in picks) {
                MediaReadDiag.onDiscovered(pick)
                // 行还在但文件已删/读不到：别为它耗满超时，直接跳过
                val readableAt = android.os.SystemClock.elapsedRealtime()
                val statBytes = MediaPicks.statSize(context, pick.uri)
                if (statBytes == null) {
                    HubLog.log("${pick.name} 源文件已不可读，跳过")
                    MediaReadDiag.onUnreadable(pick, "source_unreadable")
                    continue
                }
                // 首次可读时仅在内存里采一次早期原始样本摘要/末尾签名，不落盘也不上传
                if (MediaReadDiag.shouldSampleEarly(pick.id)) {
                    val early = if (sampleOriginals) {
                        runCatching { MediaPicks.sampleInMemory(context.contentResolver, pick.uri) }.getOrNull()
                    } else null
                    MediaReadDiag.recordEarlyReadable(pick, readableAt, statBytes, early)
                }
                // 相机建完行还在写：等大小连续 1.5s 不变再读，超时就留在水位前等下一轮
                val outcome = MediaPicks.awaitStableSizeDetailed(
                    context, pick.uri,
                    baselineSize = MediaReadDiag.baselineSize(pick.id)
                )
                MediaReadDiag.onStableWait(pick, outcome)
                val stableSize = outcome.size
                val stableMs = (outcome.releasedAtMs ?: android.os.SystemClock.elapsedRealtime()) - outcome.startedAtMs
                HubLog.log("perf stage=stable_wait media=${pick.id} ms=$stableMs bytes=${stableSize ?: 0}")
                if (stableSize == null) {
                    val tries = (attempts[pick.id] ?: 0) + 1
                    val willRetry = tries < MAX_ATTEMPTS
                    MediaReadDiag.onRetry(
                        pick, tries, MAX_ATTEMPTS, willRetry, "stable_wait_timeout",
                        pick.size, outcome.lastSize
                    )
                    if (!willRetry) {
                        attempts.remove(pick.id)
                        failed++
                        MediaReadDiag.onAbandoned(pick, "stable_wait_timeout", tries)
                        HubLog.log("${pick.name} 写入迟迟不结束，跳过")
                        continue
                    }
                    attempts[pick.id] = tries
                    HubLog.log("${pick.name} 仍在写入，留待下次")
                    blocked = true
                    retryLater()
                    break
                }
                MediaReadDiag.beginCapture(pick)
                val ok = try {
                    onPick(pick.copy(size = stableSize))
                } catch (t: Throwable) {
                    failed++
                    HubLog.log("处理 ${pick.name} 失败: ${t.message}")
                    MediaReadDiag.onCaptureRejected(pick, "on_pick_exception", stableSize)
                    false
                }
                if (!ok) {
                    val tries = (attempts[pick.id] ?: 0) + 1
                    val willRetry = tries < MAX_ATTEMPTS
                    MediaReadDiag.onRetry(
                        pick, tries, MAX_ATTEMPTS, willRetry, "capture_not_ready",
                        stableSize, MediaReadDiag.observedBytesOnReject(pick.id)
                    )
                    if (!willRetry) {
                        attempts.remove(pick.id)
                        failed++
                        MediaReadDiag.onAbandoned(pick, "capture_not_ready", tries)
                        HubLog.log("${pick.name} 多次读取不完整，跳过")
                        continue
                    }
                    attempts[pick.id] = tries
                    blocked = true
                    retryLater()
                    break
                }
                attempts.remove(pick.id)
                queued++
            }
            if (!blocked) {
                val watermark = picks.maxOf { it.id }
                if (watermark > since) prefs.mediaWatermark = watermark
            }
            HubLog.log("检测到 ${picks.size} 张新图（入队 $queued，失败 $failed），水位=${prefs.mediaWatermark}")
        } catch (t: Throwable) {
            HubLog.log("自动监听处理异常: ${t.message}")
        }
    }

    private fun hasMediaPermission(): Boolean {
        val permission = if (Build.VERSION.SDK_INT >= 33) {
            Manifest.permission.READ_MEDIA_IMAGES
        } else {
            Manifest.permission.READ_EXTERNAL_STORAGE
        }
        return context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED
    }

    companion object {
        private const val DEBOUNCE_MS = 75L
        private const val RETRY_MS = 2000L
        private const val MAX_ATTEMPTS = 3
    }
}
