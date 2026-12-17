package io.kitsune.snap2board

import android.content.Context
import java.security.SecureRandom

data class MediaCheckpoint(val dateAddedSec: Long, val id: Long) : Comparable<MediaCheckpoint> {
    override fun compareTo(other: MediaCheckpoint): Int =
        compareValuesBy(this, other, MediaCheckpoint::dateAddedSec, MediaCheckpoint::id)
}

class Prefs(context: Context) {

    private val sp = context.getSharedPreferences("snap2board", Context.MODE_PRIVATE)

    var token: String
        get() = sp.getString("token", null) ?: newToken().also {
            sp.edit().putString("token", it).apply()
        }
        set(value) {
            sp.edit().putString("token", value).apply()
        }

    var pairCode: String
        get() = sp.getString("pair_code", null) ?: regeneratePairCode()
        set(value) {
            sp.edit().putString("pair_code", value).apply()
        }

    var port: Int
        get() = sp.getInt("port", 28642)
        set(value) {
            sp.edit().putInt("port", value).apply()
        }

    var jpegQuality: Int
        get() = sp.getInt("jpeg_quality", 82)
        set(value) {
            sp.edit().putInt("jpeg_quality", value).apply()
        }

    val mediaCheckpoint: MediaCheckpoint?
        get() {
            if (!sp.contains("media_checkpoint_date_added") || !sp.contains("media_checkpoint_id")) return null
            return MediaCheckpoint(
                sp.getLong("media_checkpoint_date_added", -1L),
                sp.getLong("media_checkpoint_id", -1L)
            )
        }

    val legacyMediaWatermark: Long
        get() = sp.getLong("media_watermark", -1L)

    fun setMediaCheckpoint(checkpoint: MediaCheckpoint) {
        sp.edit()
            .putLong("media_checkpoint_date_added", checkpoint.dateAddedSec)
            .putLong("media_checkpoint_id", checkpoint.id)
            .remove("media_watermark")
            .apply()
    }

    fun hasAcceptedMediaId(id: Long): Boolean =
        id.toString() in (sp.getStringSet("accepted_media_ids", emptySet()) ?: emptySet())

    @Synchronized
    fun markAcceptedMediaId(id: Long) {
        val ids = (sp.getStringSet("accepted_media_ids", emptySet()) ?: emptySet())
            .mapNotNull(String::toLongOrNull)
            .plus(id)
            .distinct()
            .sorted()
            .takeLast(MAX_ACCEPTED_MEDIA_IDS)
            .map(Long::toString)
            .toSet()
        sp.edit().putStringSet("accepted_media_ids", ids).apply()
    }

    fun regeneratePairCode(): String {
        val code = (100000 + SecureRandom().nextInt(900000)).toString()
        sp.edit().putString("pair_code", code).apply()
        return code
    }

    private fun newToken(): String {
        val bytes = ByteArray(24)
        SecureRandom().nextBytes(bytes)
        return bytes.joinToString("") { "%02x".format(it) }
    }

    private companion object {
        const val MAX_ACCEPTED_MEDIA_IDS = 256
    }
}
