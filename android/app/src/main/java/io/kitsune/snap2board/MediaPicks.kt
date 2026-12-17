package io.kitsune.snap2board

import android.content.ContentResolver
import android.content.ContentUris
import android.content.Context
import android.database.Cursor
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Matrix
import android.media.ExifInterface
import android.net.Uri
import android.os.SystemClock
import android.provider.MediaStore
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.FilterInputStream
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest

data class MediaPick(
    val id: Long,
    val uri: Uri,
    val name: String,
    val mime: String,
    val size: Long,
    val capturedAt: Long,
    val relativePath: String = "",
    val dateTaken: Long = 0L,
    val dateAddedSec: Long = 0L
)

/** sha、字节数和末尾签名必须来自同一次读取，否则索引里的 size 会和哈希对不上。 */
data class FileDigest(val sha256: String, val size: Long, val tailSignature: String)

/** 一次读取得到的不可变 app-private 副本；quality<=0 时直接以它入队。 */
data class MediaSnapshot(
    val uri: Uri,
    val file: File,
    val digest: FileDigest
) {
    fun discard() {
        runCatching { file.delete() }
    }
}

private const val TAIL_SIZE = 32
private const val SNAPSHOT_BUFFER = 64 * 1024

private val JPEG_END = byteArrayOf(0xFF.toByte(), 0xD9.toByte())
private val SOF_MARKERS = setOf(0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF)

// 魅族相机在 JPEG 末尾追加一张 PNG（水印/缩略图），所以 JPEG 也可能以 IEND 结尾
private val PNG_END = byteArrayOf(
    0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE.toByte(), 0x42, 0x60, 0x82.toByte()
)

private fun ByteArray.endsWith(suffix: ByteArray): Boolean {
    if (size < suffix.size) return false
    for (i in suffix.indices) {
        if (this[size - suffix.size + i] != suffix[i]) return false
    }
    return true
}

/** 读一次同时落盘、算 SHA、记录末尾签名；JPEG 解析器只消费到主图 EOI。 */
private class CaptureInputStream(
    input: InputStream,
    private val output: OutputStream?,
    private val digest: MessageDigest
) : FilterInputStream(input) {
    private val buffer = ByteArray(SNAPSHOT_BUFFER)
    private val single = ByteArray(1)
    private val tail = ByteArray(TAIL_SIZE)
    private var buffered = 0
    var total = 0L
        private set

    override fun read(): Int {
        val value = super.read()
        if (value >= 0) {
            single[0] = value.toByte()
            consume(single, 0, 1)
        }
        return value
    }

    override fun read(b: ByteArray, off: Int, len: Int): Int {
        val read = super.read(b, off, len)
        if (read > 0) consume(b, off, read)
        return read
    }

    private fun consume(b: ByteArray, off: Int, len: Int) {
        var offset = off
        var remaining = len
        while (remaining > 0) {
            val count = minOf(remaining, buffer.size - buffered)
            System.arraycopy(b, offset, buffer, buffered, count)
            buffered += count
            total += count
            offset += count
            remaining -= count
            if (buffered == buffer.size) flushBuffer()
        }
    }

    private fun flushBuffer() {
        if (buffered == 0) return
        digest.update(buffer, 0, buffered)
        output?.write(buffer, 0, buffered)
        if (buffered >= TAIL_SIZE) {
            System.arraycopy(buffer, buffered - TAIL_SIZE, tail, 0, TAIL_SIZE)
        } else {
            System.arraycopy(tail, buffered, tail, 0, TAIL_SIZE - buffered)
            System.arraycopy(buffer, 0, tail, TAIL_SIZE - buffered, buffered)
        }
        buffered = 0
    }

    fun flush() = flushBuffer()

    fun tail(): ByteArray = tail.copyOf()
}

/**
 * 流式走完主图 JPEG 结构：跳过 APP/EXIF 段（缩略图的 EOI 不会被误判），
 * 支持多扫描渐进 JPEG、RST 标记和 EOI 之后的尾随数据。
 */
private class JpegMainScanner(private val input: InputStream) {

    fun scanMain(): Boolean {
        if (readByte() != 0xFF || readByte() != 0xD8) return false
        var sawFrame = false
        var sawScan = false
        var inEntropy = false
        while (true) {
            val marker = if (inEntropy) scanEntropyMarker() else readMarker()
            if (marker == null) return false
            when (marker) {
                0xD9 -> return sawFrame && sawScan
                0xD8 -> return false
                0xDA -> {
                    if (!sawFrame || !skipSegment(marker)) return false
                    sawScan = true
                    inEntropy = true
                }
                0x01, in 0xD0..0xD7 -> inEntropy = false
                else -> {
                    if (!skipSegment(marker)) return false
                    if (marker in SOF_MARKERS) sawFrame = true
                    inEntropy = false
                }
            }
        }
    }

    private fun readByte(): Int = input.read()

    private fun readMarker(): Int? {
        if (readByte() != 0xFF) return null
        var marker = readByte()
        while (marker == 0xFF) marker = readByte()
        if (marker < 0 || marker == 0x00) return null
        return marker
    }

    private fun scanEntropyMarker(): Int? {
        while (true) {
            val value = readByte()
            if (value < 0) return null
            if (value != 0xFF) continue
            var marker = readByte()
            if (marker < 0) return null
            while (marker == 0xFF) {
                marker = readByte()
                if (marker < 0) return null
            }
            when {
                marker == 0x00 -> continue
                marker in 0xD0..0xD7 -> continue
                marker == 0xD8 -> return null
                else -> return marker
            }
        }
    }

    private fun skipSegment(marker: Int): Boolean {
        val high = readByte()
        val low = readByte()
        if (high < 0 || low < 0) return false
        val length = (high shl 8) or low
        if (length < 2) return false
        val headerSize = when {
            marker in SOF_MARKERS -> 6
            marker == 0xDA -> 1
            else -> 0
        }
        if (length < 2 + headerSize) return false
        val header = ByteArray(headerSize)
        for (i in header.indices) {
            val value = readByte()
            if (value < 0) return false
            header[i] = value.toByte()
        }
        if (marker in SOF_MARKERS) {
            val height = ((header[1].toInt() and 0xFF) shl 8) or (header[2].toInt() and 0xFF)
            val width = ((header[3].toInt() and 0xFF) shl 8) or (header[4].toInt() and 0xFF)
            val components = header[5].toInt() and 0xFF
            if (width == 0 || height == 0 || components == 0 || length != 8 + 3 * components) return false
        }
        if (marker == 0xDA) {
            val components = header[0].toInt() and 0xFF
            if (components == 0 || length != 6 + 2 * components) return false
        }
        var remaining = length - 2 - headerSize
        val buffer = ByteArray(4096)
        while (remaining > 0) {
            val read = input.read(buffer, 0, minOf(buffer.size, remaining))
            if (read < 0) return false
            remaining -= read
        }
        return true
    }
}

object MediaPicks {

    data class StableWaitOutcome(
        val size: Long?,
        val startedAtMs: Long,
        val lastChangeAtMs: Long?,
        val releasedAtMs: Long?,
        val samples: Int,
        val baselineSize: Long?,
        val lastSize: Long?,
        val changeFrom: Long?,
        val changeTo: Long?
    )

    private fun tailSignature(tail: ByteArray, total: Long): String {
        if (total <= 0) return ""
        val count = minOf(TAIL_SIZE.toLong(), total).toInt()
        val start = TAIL_SIZE - count
        return buildString(count * 2) {
            for (i in start until TAIL_SIZE) append("%02x".format(tail[i]))
        }
    }

    private val BASE_PROJECTION = arrayOf(
        MediaStore.Images.Media._ID,
        MediaStore.Images.Media.DISPLAY_NAME,
        MediaStore.Images.Media.MIME_TYPE,
        MediaStore.Images.Media.SIZE,
        MediaStore.Images.Media.DATE_TAKEN,
        MediaStore.Images.Media.DATE_ADDED,
        MediaStore.MediaColumns.RELATIVE_PATH
    )

    private val SAME_SHOT_SUFFIX = Regex(""" \(\d+\)$""")

    /**
     * 同拍副本键：目录、拍摄时间、去掉严格 ` (数字)` 后缀的文件名都相同才算。
     * 缺少 DATE_TAKEN 或目录时返回 null，宁可不合并也不误伤真实连拍。
     */
    fun sameShotKey(pick: MediaPick): String? {
        if (pick.dateTaken <= 0L) return null
        val path = pick.relativePath.trim()
        if (path.isEmpty()) return null
        val base = pick.name.substringBeforeLast('.', pick.name)
        val normalized = base.replace(SAME_SHOT_SUFFIX, "")
        if (normalized.isEmpty()) return null
        return "$path|${pick.dateTaken}|$normalized"
    }

    private fun isJpeg(mime: String, name: String): Boolean =
        mime.equals("image/jpeg", true) ||
            mime.equals("image/jpg", true) ||
            name.endsWith(".jpg", true) ||
            name.endsWith(".jpeg", true)

    fun latest(context: Context, screenshotsOnly: Boolean): MediaPick? {
        val selection = if (screenshotsOnly) "${MediaStore.Images.Media.RELATIVE_PATH} LIKE ?" else null
        val args = if (screenshotsOnly) arrayOf("%/Screenshots/%") else null
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            BASE_PROJECTION,
            selection,
            args,
            "${MediaStore.Images.Media.DATE_ADDED} DESC"
        )?.use { cursor ->
            if (!cursor.moveToFirst()) return null
            return read(cursor)
        }
        return null
    }

    /** 复合时间检查点查询，短暂回看窗口用于补捞延迟出现的 MediaStore 行。 */
    fun queryNew(context: Context, checkpoint: MediaCheckpoint, lookbackSec: Long): List<MediaPick> {
        val selection = buildString {
            append("(${MediaStore.Images.Media.DATE_ADDED} > ? OR ")
            append("(${MediaStore.Images.Media.DATE_ADDED} = ? AND ${MediaStore.Images.Media._ID} > ?) OR ")
            append("${MediaStore.Images.Media.DATE_ADDED} >= ?)")
            append(" AND (${MediaStore.MediaColumns.IS_PENDING} = 0 OR ${MediaStore.MediaColumns.IS_PENDING} IS NULL)")
            append(" AND (${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR ${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ?)")
            append(" AND (${MediaStore.MediaColumns.OWNER_PACKAGE_NAME} IS NULL OR ${MediaStore.MediaColumns.OWNER_PACKAGE_NAME} != ?)")
        }
        val args = arrayOf(
            checkpoint.dateAddedSec.toString(),
            checkpoint.dateAddedSec.toString(),
            checkpoint.id.toString(),
            (checkpoint.dateAddedSec - lookbackSec).coerceAtLeast(0L).toString(),
            "DCIM/%",
            "%/Screenshots/%",
            context.packageName
        )
        val result = mutableListOf<MediaPick>()
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            BASE_PROJECTION,
            selection,
            args,
            "${MediaStore.Images.Media.DATE_ADDED} ASC, ${MediaStore.Images.Media._ID} ASC"
        )?.use { cursor ->
            while (cursor.moveToNext()) result.add(read(cursor))
        }
        return result
    }

    fun latestCheckpoint(context: Context, atMostId: Long? = null): MediaCheckpoint? {
        val selection = atMostId?.let { "${MediaStore.Images.Media._ID} <= ?" }
        val args = atMostId?.let { arrayOf(it.toString()) }
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            arrayOf(MediaStore.Images.Media._ID, MediaStore.Images.Media.DATE_ADDED),
            selection,
            args,
            "${MediaStore.Images.Media.DATE_ADDED} DESC, ${MediaStore.Images.Media._ID} DESC"
        )?.use { cursor ->
            if (cursor.moveToFirst()) {
                return MediaCheckpoint(
                    if (cursor.isNull(1)) 0L else cursor.getLong(1),
                    cursor.getLong(0)
                )
            }
        }
        return null
    }

    fun sha256(data: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(data).joinToString("") { "%02x".format(it) }

    private val prepareLock = Any()

    fun prepareForTransfer(context: Context, pick: MediaPick, quality: Int): MediaPick {
        if (quality <= 0) return pick
        synchronized(prepareLock) {
            return prepareForTransferLocked(context, pick, quality)
        }
    }

    private fun prepareForTransferLocked(context: Context, pick: MediaPick, quality: Int): MediaPick {
        val directory = File(context.filesDir, "transcoded")
        if (!directory.exists()) directory.mkdirs()
        val output = File(directory, "${pick.id}_$quality.jpg")
        val tmp = File(directory, "${pick.id}_$quality.tmp")
        if (!output.exists() || output.length() == 0L) {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            val boundsStream = context.contentResolver.openInputStream(pick.uri)
                ?: throw IllegalStateException("无法读取图片")
            boundsStream.use { BitmapFactory.decodeStream(it, null, bounds) }
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) {
                throw IllegalStateException("无法读取图片尺寸")
            }
            var sample = 1
            while (maxOf(bounds.outWidth, bounds.outHeight) / sample > 3000) sample *= 2
            val options = BitmapFactory.Options().apply { inSampleSize = sample }
            val bitmap = context.contentResolver.openInputStream(pick.uri)?.use {
                BitmapFactory.decodeStream(it, null, options)
            } ?: throw IllegalStateException("无法解码图片")
            val orientation = context.contentResolver.openInputStream(pick.uri)?.use {
                ExifInterface(it).getAttributeInt(ExifInterface.TAG_ORIENTATION, ExifInterface.ORIENTATION_NORMAL)
            } ?: ExifInterface.ORIENTATION_NORMAL
            val matrix = Matrix().apply {
                when (orientation) {
                    ExifInterface.ORIENTATION_ROTATE_90 -> postRotate(90f)
                    ExifInterface.ORIENTATION_ROTATE_180 -> postRotate(180f)
                    ExifInterface.ORIENTATION_ROTATE_270 -> postRotate(270f)
                    ExifInterface.ORIENTATION_FLIP_HORIZONTAL -> postScale(-1f, 1f)
                    ExifInterface.ORIENTATION_FLIP_VERTICAL -> postScale(1f, -1f)
                    ExifInterface.ORIENTATION_TRANSPOSE -> { postScale(-1f, 1f); postRotate(90f) }
                    ExifInterface.ORIENTATION_TRANSVERSE -> { postScale(-1f, 1f); postRotate(270f) }
                }
            }
            val oriented = if (orientation == ExifInterface.ORIENTATION_NORMAL || orientation == ExifInterface.ORIENTATION_UNDEFINED) {
                bitmap
            } else {
                Bitmap.createBitmap(bitmap, 0, 0, bitmap.width, bitmap.height, matrix, true).also { bitmap.recycle() }
            }
            try {
                FileOutputStream(tmp).use { stream ->
                    if (!oriented.compress(Bitmap.CompressFormat.JPEG, quality.coerceIn(1, 100), stream)) {
                        throw IllegalStateException("JPEG 压缩失败")
                    }
                }
                if (!tmp.renameTo(output)) throw IllegalStateException("保存压缩图片失败")
            } finally {
                if (oriented !== bitmap) oriented.recycle()
                else bitmap.recycle()
                tmp.delete()
            }
        }
        return pick.copy(
            uri = Uri.fromFile(output),
            name = pick.name.substringBeforeLast('.', pick.name) + ".jpg",
            mime = "image/jpeg",
            size = output.length()
        )
    }

    /**
     * 边读边算哈希并判断完整性。JPEG 用结构解析到主图 EOI，哈希仍覆盖整个文件
     * （含尾随数据），保证索引里的 size/SHA 与 /content 实际字节一致。
     */
    fun digest(resolver: ContentResolver, uri: Uri, mime: String): FileDigest? {
        val stream = try {
            resolver.openInputStream(uri)
        } catch (t: Throwable) {
            null
        } ?: return null
        val digest = MessageDigest.getInstance("SHA-256")
        return try {
            stream.use { raw ->
                val capture = CaptureInputStream(BufferedInputStream(raw, SNAPSHOT_BUFFER), null, digest)
                if (isJpeg(mime, uri.lastPathSegment ?: "")) {
                    if (!JpegMainScanner(capture).scanMain()) return null
                    drain(capture)
                } else {
                    drain(capture)
                }
                capture.flush()
                val total = capture.total
                val tail = capture.tail()
                if (!isJpeg(mime, uri.lastPathSegment ?: "") && !looksComplete(mime, tail, total)) return null
                if (total < 16) return null
                FileDigest(hex(digest.digest()), total, tailSignature(tail, total))
            }
        } catch (t: Throwable) {
            null
        }
    }

    /**
     * 早期诊断样本：只在内存中流式算原始文件 SHA 和末尾签名，不落盘也不进入上传路径。
     * 读取失败返回 null；即使文件尚未写完也照实返回当前样本。
     */
    fun sampleInMemory(resolver: ContentResolver, uri: Uri): FileDigest? {
        val stream = try {
            resolver.openInputStream(uri)
        } catch (t: Throwable) {
            null
        } ?: return null
        val digest = MessageDigest.getInstance("SHA-256")
        return try {
            stream.use { raw ->
                val capture = CaptureInputStream(BufferedInputStream(raw, SNAPSHOT_BUFFER), null, digest)
                drain(capture)
                capture.flush()
                val total = capture.total
                val tail = capture.tail()
                FileDigest(hex(digest.digest()), total, tailSignature(tail, total))
            }
        } catch (t: Throwable) {
            null
        }
    }

    /**
     * 一次读取得到不可变 app-private 快照。JPEG 只保留主图到 EOI（不含魅族追加的
     * PNG 水印尾），非 JPEG 仍按原来的末尾签名判断完整性。
     */
    fun captureSnapshot(context: Context, pick: MediaPick): MediaSnapshot? {
        val directory = File(context.filesDir, "transcoded")
        if (!directory.exists()) directory.mkdirs()
        val jpeg = isJpeg(pick.mime, pick.name)
        val file = try {
            File.createTempFile("s2b_${pick.id}_", if (jpeg) ".jpg" else ".img", directory)
        } catch (t: Throwable) {
            return null
        }
        val stream = try {
            context.contentResolver.openInputStream(pick.uri)
        } catch (t: Throwable) {
            null
        }
        if (stream == null) {
            file.delete()
            return null
        }
        val digest = MessageDigest.getInstance("SHA-256")
        val output = BufferedOutputStream(FileOutputStream(file), SNAPSHOT_BUFFER)
        val capture = CaptureInputStream(BufferedInputStream(stream, SNAPSHOT_BUFFER), output, digest)
        var keep = false
        try {
            if (jpeg) {
                if (!JpegMainScanner(capture).scanMain()) return null
                capture.flush()
                output.flush()
                val total = capture.total
                HubLog.log(
                    "perf stage=main_complete pick=${pick.id} ms=${SystemClock.elapsedRealtime()} bytes=$total"
                )
                val tail = capture.tail()
                val sha = hex(digest.digest())
                HubLog.log(
                    "perf stage=snapshot pick=${pick.id} ms=${SystemClock.elapsedRealtime()} " +
                        "bytes=$total sha256_prefix=${sha.take(12)}"
                )
                keep = true
                return MediaSnapshot(Uri.fromFile(file), file, FileDigest(sha, total, tailSignature(tail, total)))
            }
            drain(capture)
            capture.flush()
            val total = capture.total
            val tail = capture.tail()
            if (!looksComplete(pick.mime, tail, total)) return null
            val sha = hex(digest.digest())
            HubLog.log(
                "perf stage=snapshot pick=${pick.id} ms=${SystemClock.elapsedRealtime()} " +
                    "bytes=$total sha256_prefix=${sha.take(12)}"
            )
            keep = true
            return MediaSnapshot(Uri.fromFile(file), file, FileDigest(sha, total, tailSignature(tail, total)))
        } catch (t: Throwable) {
            return null
        } finally {
            runCatching { output.close() }
            runCatching { capture.close() }
            if (!keep) file.delete()
        }
    }

    private fun drain(input: InputStream) {
        val buffer = ByteArray(SNAPSHOT_BUFFER)
        while (input.read(buffer) >= 0) {
            // 读到 EOF；CaptureInputStream 内部已同时更新 SHA 和末尾签名
        }
    }

    private fun hex(data: ByteArray): String = data.joinToString("") { "%02x".format(it) }

    private fun looksComplete(mime: String, tail: ByteArray, total: Long): Boolean {
        if (total < 16) return false
        val t = if (total >= tail.size) tail else tail.copyOfRange(tail.size - total.toInt(), tail.size)
        return when (mime.lowercase()) {
            "image/jpeg" -> t.endsWith(JPEG_END) || t.endsWith(PNG_END)
            "image/png" -> t.endsWith(PNG_END)
            else -> true
        }
    }

    /** 文件当前的真实长度；MediaStore 的 SIZE 列在相机写盘期间会是旧值，不能拿它当长度。 */
    fun statSize(context: Context, uri: Uri): Long? {
        return try {
            context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { descriptor ->
                val size = try {
                    if (descriptor.length >= 0) descriptor.length else descriptor.parcelFileDescriptor.statSize
                } catch (t: Throwable) {
                    -1L
                }
                size.takeIf { it > 0 }
            }
        } catch (t: Throwable) {
            null
        }
    }

    /**
     * 魅族相机建完 MediaStore 行后还会继续写好几秒，中间会停顿超过 400ms，
     * 所以要求大小连续静默 1.5s 才算写完（1.5s 内增量读 6 次）。
     * 诊断字段只记录原判据的采样/放行时刻，放行保护本身保持不变。
     */
    fun awaitStableSizeDetailed(
        context: Context,
        uri: Uri,
        timeoutMs: Long = 20000L,
        baselineSize: Long? = null
    ): StableWaitOutcome {
        val startedAt = SystemClock.elapsedRealtime()
        val deadline = startedAt + timeoutMs
        var last = -1L
        var repeats = 0
        var samples = 0
        var lastObserved: Long? = null
        var observedBefore: Long? = baselineSize?.takeIf { it > 0L }
        var lastChangeAt: Long? = null
        var changeFrom: Long? = null
        var changeTo: Long? = null
        while (true) {
            val now = SystemClock.elapsedRealtime()
            val size = statSize(context, uri) ?: -1L
            samples++
            if (size > 0 && size == last) {
                repeats++
            } else {
                repeats = 0
            }
            if (size > 0) {
                // 首次采样只建立基准；连续采样间或跨重试的差异才算“采样发现长度变化”
                if (observedBefore != null && observedBefore != size) {
                    lastChangeAt = now
                    changeFrom = observedBefore
                    changeTo = size
                }
                observedBefore = size
                lastObserved = size
                last = size
            }
            if (repeats >= STABLE_REPEATS) {
                return StableWaitOutcome(
                    size = size,
                    startedAtMs = startedAt,
                    lastChangeAtMs = lastChangeAt,
                    releasedAtMs = SystemClock.elapsedRealtime(),
                    samples = samples,
                    baselineSize = baselineSize,
                    lastSize = lastObserved,
                    changeFrom = changeFrom,
                    changeTo = changeTo
                )
            }
            if (SystemClock.elapsedRealtime() >= deadline) {
                return StableWaitOutcome(
                    size = null,
                    startedAtMs = startedAt,
                    lastChangeAtMs = lastChangeAt,
                    releasedAtMs = null,
                    samples = samples,
                    baselineSize = baselineSize,
                    lastSize = lastObserved,
                    changeFrom = changeFrom,
                    changeTo = changeTo
                )
            }
            try {
                Thread.sleep(STABLE_INTERVAL_MS)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                return StableWaitOutcome(
                    size = null,
                    startedAtMs = startedAt,
                    lastChangeAtMs = lastChangeAt,
                    releasedAtMs = null,
                    samples = samples,
                    baselineSize = baselineSize,
                    lastSize = lastObserved,
                    changeFrom = changeFrom,
                    changeTo = changeTo
                )
            }
        }
    }

    fun awaitStableSize(context: Context, uri: Uri, timeoutMs: Long = 20000L): Long? =
        awaitStableSizeDetailed(context, uri, timeoutMs).size

    private const val STABLE_INTERVAL_MS = 250L
    private const val STABLE_REPEATS = 5

    private fun read(cursor: Cursor): MediaPick {
        val id = cursor.getLong(0)
        val name = cursor.getString(1) ?: "image"
        val mime = cursor.getString(2) ?: "image/jpeg"
        val size = cursor.getLong(3)
        val taken = if (cursor.isNull(4)) 0L else cursor.getLong(4)
        val added = if (cursor.isNull(5)) 0L else cursor.getLong(5)
        val relativePath = cursor.getString(6) ?: ""
        val capturedAt = if (taken > 0) taken else added * 1000
        val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, id)
        return MediaPick(id, uri, name, mime, size, capturedAt, relativePath, taken, added)
    }
}
