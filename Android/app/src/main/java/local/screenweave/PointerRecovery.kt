package local.screenweave

/** An already-bound worker can sleep with its trusted source. Never start a
 * worker while dark or keep one for a different, paused or temporary peer. */
internal class PointerSession {
    enum class Mode { OFF, RECEIVING, ASLEEP, REJOINING }
    @Volatile var mode = Mode.OFF
        private set
    private var owner: String? = null
    fun update(receive: Boolean, trustedSource: String?, dark: Boolean, bound: Boolean): Boolean {
        val next = when {
            receive && !dark -> Mode.RECEIVING
            !bound || trustedSource == null || trustedSource != owner -> Mode.OFF
            dark -> Mode.ASLEEP
            mode == Mode.ASLEEP || mode == Mode.REJOINING -> Mode.REJOINING
            else -> Mode.OFF
        }
        owner = if (next == Mode.OFF) null else trustedSource
        if (mode == next) return false
        mode = next
        return true
    }
}

/** Keep each press on the path that received its down. A Shizuku rebind can
 * finish while the fallback is still dragging or completing a queued tap. */
internal class PointerRoute {
    enum class Path { TOUCH, NATIVE, DISCARD }
    var buttons = 0
        private set
    private var owner = Path.TOUCH
    fun reset() { buttons = 0; owner = Path.TOUCH }
    fun lostNative() {
        if (buttons != 0 && owner == Path.NATIVE) owner = Path.DISCARD
    }
    fun path(native: Boolean, touchBusy: Boolean): Path {
        if (buttons != 0) return owner
        return if (native && !touchBusy) Path.NATIVE else Path.TOUCH
    }
    fun button(code: Int, down: Boolean, native: Boolean, touchBusy: Boolean): Path {
        if (code !in 1..5) return Path.DISCARD
        val bit = 1 shl (code - 1)
        if (((buttons and bit) != 0) == down) return Path.DISCARD
        if (!native) lostNative()
        if (buttons == 0) owner = path(native, touchBusy)
        buttons = if (down) buttons or bit else buttons and bit.inv()
        return owner
    }
}

/** One bounded attempt group. After failure, only a real foreground return,
 * a later cross-screen entry or an explicit reconnect can start another. */
internal class PointerRetry {
    private var attempts = 0
    private var retryAfter: Long? = null
    private var nextNotice = 0L
    private val backoff = longArrayOf(650, 1800, 4200)
    fun restart() { attempts = 0; retryAfter = null }
    fun stable() { restart(); nextNotice = 0L }
    fun failure(now: Long, transient: Boolean): Long? {
        if (transient && attempts < backoff.size) return backoff[attempts++]
        retryAfter = now + 60_000
        return null
    }
    fun resume(now: Long, foreground: Boolean): Boolean {
        val due = retryAfter ?: return false
        if (!foreground && now < due) return false
        restart()
        return true
    }
    fun notifyOnce(now: Long): Boolean {
        if (now < nextNotice) return false
        nextNotice = now + 15 * 60_000
        return true
    }
}
