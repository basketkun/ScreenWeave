package local.screenweave;

// Called only by the local app. No arbitrary command, key, file, or network API.
interface IMouseChannel {
    boolean ready() = 0;
    boolean pointer(int kind, int display, float x, float y, int button, boolean pressed, float horizontal, float vertical) = 1;
    void releaseMouse() = 2;
    void destroy() = 16777114;
}
