package git.artdeell.dnbootstrap.input;

import static git.artdeell.dnbootstrap.input.ControllerBindings.Action;
import static git.artdeell.dnbootstrap.input.ControllerBindings.Control;

import android.app.Activity;
import android.content.Context;
import android.hardware.input.InputManager;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import android.widget.TextView;

import java.util.EnumMap;
import java.util.EnumSet;
import java.util.LinkedHashSet;
import java.util.Set;

import git.artdeell.dnbootstrap.glfw.GLFW;

/** Translates an Android gamepad to the same GLFW inputs used by the desktop client. */
public final class GamepadInput implements InputManager.InputDeviceListener {
    private static final int LEFT_CLICK = -1, RIGHT_CLICK = -2;
    private ControllerBindings bindings;
    private final InputManager devices;
    private final View surface, cursor;
    private final TextView layerLabel;
    private final EnumSet<Control> keys = EnumSet.noneOf(Control.class);
    private final EnumSet<Control> axes = EnumSet.noneOf(Control.class);
    private final EnumMap<Control, Integer> buttons = new EnumMap<>(Control.class);
    private final Set<Integer> sent = new LinkedHashSet<>();
    private final Set<Integer> wanted = new LinkedHashSet<>();
    private final Runnable hideLabel;
    private final Runnable frame = this::updateFrame;
    private boolean activePad, alt, framePending;
    private int deviceId = -1;
    private long frameTime;
    private float lx, ly, rx, ry;

    public GamepadInput(Activity activity, View surface, View cursor, TextView label) {
        bindings = new ControllerBindings(activity);
        devices = (InputManager) activity.getSystemService(Context.INPUT_SERVICE);
        this.surface = surface;
        this.cursor = cursor;
        layerLabel = label;
        hideLabel = () -> layerLabel.setVisibility(View.GONE);
        devices.registerInputDeviceListener(this, null);
    }

    private static boolean isPad(InputEvent event) {
        return event.isFromSource(InputDevice.SOURCE_GAMEPAD) ||
                event.isFromSource(InputDevice.SOURCE_JOYSTICK) ||
                event.isFromSource(InputDevice.SOURCE_DPAD);
    }

    private static Control button(int code) {
        switch (code) {
            case KeyEvent.KEYCODE_BUTTON_A: return Control.A;
            case KeyEvent.KEYCODE_BUTTON_B: return Control.B;
            case KeyEvent.KEYCODE_BUTTON_X: return Control.X;
            case KeyEvent.KEYCODE_BUTTON_Y: return Control.Y;
            case KeyEvent.KEYCODE_BUTTON_L1: return Control.LB;
            case KeyEvent.KEYCODE_BUTTON_R1: return Control.RB;
            case KeyEvent.KEYCODE_BUTTON_L2: return Control.LT;
            case KeyEvent.KEYCODE_BUTTON_R2: return Control.RT;
            case KeyEvent.KEYCODE_BUTTON_THUMBL: return Control.L3;
            case KeyEvent.KEYCODE_BUTTON_THUMBR: return Control.R3;
            case KeyEvent.KEYCODE_BUTTON_START: return Control.START;
            case KeyEvent.KEYCODE_BUTTON_SELECT: return Control.SELECT;
            case KeyEvent.KEYCODE_DPAD_UP: return Control.UP;
            case KeyEvent.KEYCODE_DPAD_DOWN: return Control.DOWN;
            case KeyEvent.KEYCODE_DPAD_LEFT: return Control.LEFT;
            case KeyEvent.KEYCODE_DPAD_RIGHT: return Control.RIGHT;
            default: return null;
        }
    }

    private void usePad(int id) {
        if (deviceId != id) {
            reset();
            deviceId = id;
        }
        if (activePad) return;
        activePad = true;
        TouchInputBridge.cancelHeld();
        nativeSetControllerOverlay(bindings.autoHide());
        cursor.setVisibility(View.VISIBLE);
    }

    public void touch() {
        if (!activePad) return;
        activePad = false;
        nativeSetControllerOverlay(false);
        cursor.setVisibility(View.GONE);
        clearHeld();
    }

    public boolean key(KeyEvent e) {
        if (!isPad(e)) return false;
        Control c = button(e.getKeyCode());
        if (c == null) return false;
        boolean down = e.getAction() == KeyEvent.ACTION_DOWN;
        if (!down && e.getAction() != KeyEvent.ACTION_UP) return false;
        if (down && e.getRepeatCount() == 0) usePad(e.getDeviceId());
        if (activePad && deviceId == e.getDeviceId() && e.getRepeatCount() == 0) {
            setControl(c, down, keys);
            reconcile();
        }
        return true;
    }

    public boolean motion(MotionEvent e) {
        if (!e.isFromSource(InputDevice.SOURCE_JOYSTICK) || e.getActionMasked() != MotionEvent.ACTION_MOVE)
            return false;
        InputDevice device = e.getDevice();
        InputDevice.MotionRange z = device == null ? null : device.getMotionRange(MotionEvent.AXIS_Z, e.getSource());
        boolean alternate = device != null && (z == null || z.getMin() >= 0) &&
                device.getMotionRange(MotionEvent.AXIS_RX, e.getSource()) != null;
        float leftX = axis(e, MotionEvent.AXIS_X), leftY = axis(e, MotionEvent.AXIS_Y);
        float rightX = axis(e, alternate ? MotionEvent.AXIS_RX : MotionEvent.AXIS_Z);
        float rightY = axis(e, alternate ? MotionEvent.AXIS_RY : MotionEvent.AXIS_RZ);
        float hatX = e.getAxisValue(MotionEvent.AXIS_HAT_X), hatY = e.getAxisValue(MotionEvent.AXIS_HAT_Y);
        float lt = Math.max(e.getAxisValue(MotionEvent.AXIS_LTRIGGER), e.getAxisValue(MotionEvent.AXIS_BRAKE));
        float rt = Math.max(e.getAxisValue(MotionEvent.AXIS_RTRIGGER), e.getAxisValue(MotionEvent.AXIS_GAS));
        if (leftX != 0 || leftY != 0 || rightX != 0 || rightY != 0 || Math.abs(hatX) > .5f ||
                Math.abs(hatY) > .5f || lt > .5f || rt > .5f) usePad(e.getDeviceId());
        if (!activePad || e.getDeviceId() != deviceId) return true;
        lx = leftX; ly = leftY; rx = rightX; ry = rightY;
        analog(Control.LT, lt); analog(Control.RT, rt);
        analog(Control.LEFT, -hatX); analog(Control.RIGHT, hatX);
        analog(Control.UP, -hatY); analog(Control.DOWN, hatY);
        reconcile();
        scheduleFrame();
        return true;
    }

    private float axis(MotionEvent e, int code) {
        float value = e.getAxisValue(code);
        float flat = bindings.deadZone() / 100f;
        InputDevice device = e.getDevice();
        InputDevice.MotionRange range = device == null ? null : device.getMotionRange(code, e.getSource());
        if (range != null) flat = Math.max(flat, range.getFlat());
        if (Math.abs(value) <= flat || flat >= 1f) return 0;
        return Math.copySign(Math.min(1f, (Math.abs(value) - flat) / (1f - flat)), value);
    }

    private void analog(Control control, float magnitude) {
        setControl(control, magnitude > (axes.contains(control) ? .25f : .5f), axes);
    }

    private void setControl(Control c, boolean down, EnumSet<Control> source) {
        boolean before = keys.contains(c) || axes.contains(c);
        if (down) source.add(c); else source.remove(c);
        boolean now = keys.contains(c) || axes.contains(c);
        if (before == now) return;
        if (c == bindings.modifier()) {
            if (bindings.holdAlt() || now) changeLayer(bindings.holdAlt() ? now : !alt);
        } else if (now) {
            assign(c, true);
        } else {
            buttons.remove(c);
        }
    }

    private void changeLayer(boolean next) {
        if (alt == next) return;
        alt = next;
        // Release old outputs before interpreting buttons still held under the new layer.
        buttons.clear();
        releaseSent();
        for (Control c : Control.values()) {
            if (c != bindings.modifier() && (axes.contains(c) || keys.contains(c))) assign(c, false);
        }
        layerLabel.setText(alt ? "Alt" : "Main");
        layerLabel.setVisibility(View.VISIBLE);
        layerLabel.removeCallbacks(hideLabel);
        layerLabel.postDelayed(hideLabel, 1250);
    }

    private void assign(Control c, boolean edge) {
        Action action = bindings.get(c, alt);
        if (action == Action.INHERIT) action = bindings.get(c, false);
        boolean world = GLFW.isGrabbing();
        switch (action) {
            case JUMP_CONFIRM: buttons.put(c, world ? 32 : LEFT_CLICK); break;
            case SNEAK_BACK: buttons.put(c, world ? 340 : 256); break;
            case ATTACK: buttons.put(c, LEFT_CLICK); break;
            case USE: buttons.put(c, RIGHT_CLICK); break;
            case KEYBOARD: if (edge) TouchInputBridge.showKeyboard(); break;
            case PREVIOUS: if (edge) nativeScroll(1); break;
            case NEXT: if (edge) nativeScroll(-1); break;
            default: if (action.key >= 0) buttons.put(c, action.key);
        }
    }

    private void reconcile() {
        wanted.clear();
        wanted.addAll(buttons.values());
        // Leave both sticks available as menu pointers when the game releases its mouse grab.
        if (GLFW.isGrabbing()) {
            float x = bindings.swapSticks(alt) ? rx : lx;
            float y = bindings.swapSticks(alt) ? ry : ly;
            if (x < 0) wanted.add((int)'A');
            if (x > 0) wanted.add((int)'D');
            if (y < 0) wanted.add((int)'W');
            if (y > 0) wanted.add((int)'S');
        }
        // Keep modifiers active through clicks when releasing a chord, set them first on press.
        for (int output : sent) if (!wanted.contains(output) && !modifier(output)) emit(output, false, sent);
        for (int output : sent) if (!wanted.contains(output) && modifier(output)) emit(output, false, wanted);
        for (int output : wanted) if (!sent.contains(output) && modifier(output)) emit(output, true, wanted);
        for (int output : wanted) if (!sent.contains(output) && !modifier(output)) emit(output, true, wanted);
        sent.clear();
        sent.addAll(wanted);
    }

    private static boolean modifier(int output) { return output == 340 || output == 341; }
    private static void emit(int output, boolean down, Set<Integer> state) {
        int mods = (state.contains(340) ? 1 : 0) | (state.contains(341) ? 2 : 0);
        if (output < 0) GLFW.sendMouseEvent(output == LEFT_CLICK ? 0 : 1, down ? 1 : 0, mods);
        else GLFW.sendKeyEvent(output, down ? 1 : 0, mods);
    }

    private void releaseSent() {
        wanted.clear();
        for (int output : sent) if (!modifier(output)) emit(output, false, sent);
        for (int output : sent) if (modifier(output)) emit(output, false, wanted);
        sent.clear();
    }

    private void scheduleFrame() {
        if (framePending || (lx == 0 && ly == 0 && rx == 0 && ry == 0)) return;
        if (frameTime == 0) frameTime = SystemClock.uptimeMillis();
        framePending = true;
        surface.postOnAnimation(frame);
    }

    private void updateFrame() {
        framePending = false;
        long now = SystemClock.uptimeMillis();
        float seconds = Math.min(50, now - frameTime) / 1000f;
        frameTime = now;
        boolean world = GLFW.isGrabbing();
        boolean swap = bindings.swapSticks(alt);
        float x = swap ? lx : rx, y = swap ? ly : ry;
        if (!world) {
            x = Math.max(-1f, Math.min(1f, lx + rx));
            y = Math.max(-1f, Math.min(1f, ly + ry));
        } else if (bindings.invertY()) {
            y = -y;
        }
        int height = surface.getHeight();
        if ((x != 0 || y != 0) && height > 0 && surface.getWidth() > 0) {
            float speed = (world ? bindings.lookSpeed() : bindings.cursorSpeed()) / 100f;
            float distance = speed * seconds * height * (world ? 1.3f : .85f);
            nativeMove(x * distance / surface.getWidth(), y * distance / height);
        }
        reconcile();
        scheduleFrame();
        if (!framePending) frameTime = 0;
    }

    private void clearHeld() {
        releaseSent();
        buttons.clear(); axes.clear(); keys.clear();
        lx = ly = rx = ry = 0;
        frameTime = 0;
        framePending = false;
        surface.removeCallbacks(frame);
        if (bindings.holdAlt()) alt = false;
    }

    public void reset() {
        clearHeld();
        deviceId = -1;
        activePad = false;
        nativeSetControllerOverlay(false);
        cursor.setVisibility(View.GONE);
        layerLabel.removeCallbacks(hideLabel);
        layerLabel.setVisibility(View.GONE);
    }

    public void reloadBindings(Context context) {
        bindings = new ControllerBindings(context);
    }

    public void close() {
        reset();
        devices.unregisterInputDeviceListener(this);
    }

    @Override public void onInputDeviceRemoved(int id) { if (deviceId == id) reset(); }
    @Override public void onInputDeviceChanged(int id) { if (deviceId == id) reset(); }
    @Override public void onInputDeviceAdded(int id) {}

    private static native void nativeMove(double dx, double dy);
    private static native void nativeScroll(int amount);
    private static native void nativeSetControllerOverlay(boolean hidden);
}
