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
import java.io.File
import java.io.FileOutputStream
import java.security.MessageDigest

data class MediaPick(
    val id: Long,
    val uri: Uri,
    val name: String,
    val mime: String,
    val size: Long,
    val capturedAt: Long
)

/** sha、字节数和末尾签名必须来自同一次读取，否则索引里的 size 会和哈希对不上。 */
data class FileDigest(val sha256: String, val size: Long, val tailSignature: String)

private const val TAIL_SIZE = 32

private val JPEG_END = byteArrayOf(0xFF.toByte(), 0xD9.toByte())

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
        MediaStore.Images.Media.DATE_ADDED
    )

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

    /** 只返回 _id 大于水位、仍在白名单目录里的图片，按最新 _id 优先。 */
    fun queryNew(context: Context, sinceId: Long): List<MediaPick> {
        val projection = BASE_PROJECTION + MediaStore.MediaColumns.RELATIVE_PATH
        val selection = buildString {
            append("${MediaStore.Images.Media._ID} > ?")
            append(" AND (${MediaStore.MediaColumns.IS_PENDING} = 0 OR ${MediaStore.MediaColumns.IS_PENDING} IS NULL)")
            append(" AND (${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR ${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ?)")
            append(" AND (${MediaStore.MediaColumns.OWNER_PACKAGE_NAME} IS NULL OR ${MediaStore.MediaColumns.OWNER_PACKAGE_NAME} != ?)")
        }
        val args = arrayOf(
            sinceId.toString(),
            // 魅族相机把照片直接落在 DCIM/ 根目录（P2026….jpg），不是 DCIM/Camera/
            "DCIM/%",
            "%/Screenshots/%",
            context.packageName
        )
        val result = mutableListOf<MediaPick>()
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            projection,
            selection,
            args,
            "${MediaStore.Images.Media._ID} DESC"
        )?.use { cursor ->
            while (cursor.moveToNext()) {
                result.add(read(cursor))
            }
        }
        return result
    }

    fun maxId(context: Context): Long {
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            arrayOf(MediaStore.Images.Media._ID),
            null,
            null,
            "${MediaStore.Images.Media._ID} DESC"
        )?.use { cursor ->
            if (cursor.moveToFirst()) return cursor.getLong(0)
        }
        return 0L
    }

    fun sha256(data: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(data).joinToString("") { "%02x".format(it) }

    fun prepareForTransfer(context: Context, pick: MediaPick, quality: Int): MediaPick {
        if (quality <= 0) return pick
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
     * 边读边算哈希，并检查文件尾是否完整。相机写完前 openInputStream 读到的是一段
     * 截断的 JPEG（字节数还会继续涨），这种半成品不能入队。
     */
    fun digest(resolver: ContentResolver, uri: Uri, mime: String): FileDigest? {
        val digest = MessageDigest.getInstance("SHA-256")
        val stream = try {
            resolver.openInputStream(uri)
        } catch (t: Throwable) {
            null
        } ?: return null
        var total = 0L
        val tail = ByteArray(TAIL_SIZE)
        stream.use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
                if (read >= TAIL_SIZE) {
                    System.arraycopy(buffer, read - TAIL_SIZE, tail, 0, TAIL_SIZE)
                } else {
                    System.arraycopy(tail, read, tail, 0, TAIL_SIZE - read)
                    System.arraycopy(buffer, 0, tail, TAIL_SIZE - read, read)
                }
                total += read
            }
        }
        if (!looksComplete(mime, tail, total)) return null
        return FileDigest(
            digest.digest().joinToString("") { "%02x".format(it) },
            total,
            tailSignature(tail, total)
        )
    }

    /**
     * 早期诊断样本：只在内存中流式算原始文件 SHA 和末尾签名，不落盘也不进入上传路径。
     * 读取失败返回 null；即使文件尚未写完也照实返回当前样本。
     */
    fun sampleInMemory(resolver: ContentResolver, uri: Uri): FileDigest? {
        val digest = MessageDigest.getInstance("SHA-256")
        val stream = try {
            resolver.openInputStream(uri)
        } catch (t: Throwable) {
            null
        } ?: return null
        var total = 0L
        val tail = ByteArray(TAIL_SIZE)
        try {
            stream.use { input ->
                val buffer = ByteArray(64 * 1024)
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    digest.update(buffer, 0, read)
                    if (read >= TAIL_SIZE) {
                        System.arraycopy(buffer, read - TAIL_SIZE, tail, 0, TAIL_SIZE)
                    } else {
                        System.arraycopy(tail, read, tail, 0, TAIL_SIZE - read)
                        System.arraycopy(buffer, 0, tail, TAIL_SIZE - read, read)
                    }
                    total += read
                }
            }
        } catch (t: Throwable) {
            return null
        }
        return FileDigest(
            digest.digest().joinToString("") { "%02x".format(it) },
            total,
            tailSignature(tail, total)
        )
    }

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
        val added = cursor.getLong(5)
        val capturedAt = if (taken > 0) taken else added * 1000
        val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, id)
        return MediaPick(id, uri, name, mime, size, capturedAt)
    }
}
