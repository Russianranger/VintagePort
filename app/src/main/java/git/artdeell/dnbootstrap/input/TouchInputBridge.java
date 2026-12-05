package git.artdeell.dnbootstrap.input;

import android.app.Activity;
import android.view.MotionEvent;
import android.util.Log;
import android.view.View;

import java.lang.ref.WeakReference;

/**
 * Transports Android pointers to the TouchController Vintage Story mod.
 * This class deliberately contains no widgets, layout or gameplay rules.
 */
public final class TouchInputBridge {
    private static final int ACTION_DOWN = 0;
    private static final int ACTION_MOVE = 1;
    private static final int ACTION_UP = 2;
    private static final int ACTION_CANCEL = 3;

    private static WeakReference<Activity> activityRef = new WeakReference<>(null);
    private static WeakReference<View> surfaceRef = new WeakReference<>(null);
    private static WeakReference<TouchCharInput> charInputRef = new WeakReference<>(null);
    private static boolean metricsLogged = false;
    private static MotionEvent heldTouch;

    private TouchInputBridge() {
    }

    public static void attach(Activity activity, View surface, TouchCharInput charInput) {
        activityRef = new WeakReference<>(activity);
        surfaceRef = new WeakReference<>(surface);
        charInputRef = new WeakReference<>(charInput);
    }

    public static void cancelHeld() {
        if (heldTouch == null) return;
        MotionEvent cancel = MotionEvent.obtain(heldTouch);
        cancel.setAction(MotionEvent.ACTION_CANCEL);
        dispatch(cancel);
        cancel.recycle();
    }

    public static void dispatch(MotionEvent event) {
        View surface = surfaceRef.get();
        if(surface == null) return;
        int width = surface.getWidth();
        int height = surface.getHeight();
        if(width <= 0 || height <= 0) return;

        int[] location = new int[2];
        surface.getLocationOnScreen(location);
        if(!metricsLogged) {
            metricsLogged = true;
            Log.i("TouchInputBridge", "Surface " + width + "x" + height + " at " + location[0] + "," + location[1]
                    + "; first event at " + event.getX() + "," + event.getY());
        }

        int action = event.getActionMasked();
        int actionIndex = event.getActionIndex();
        if (action != MotionEvent.ACTION_DOWN && heldTouch == null) return;
        if (heldTouch != null) heldTouch.recycle();
        heldTouch = action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL
                ? null : MotionEvent.obtain(event);
        switch(action) {
            case MotionEvent.ACTION_DOWN:
            case MotionEvent.ACTION_POINTER_DOWN:
                send(ACTION_DOWN, event, actionIndex, width, height, location);
                break;
            case MotionEvent.ACTION_MOVE:
                for(int i = 0; i < event.getPointerCount(); i++) {
                    send(ACTION_MOVE, event, i, width, height, location);
                }
                break;
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_POINTER_UP:
                send(ACTION_UP, event, actionIndex, width, height, location);
                break;
            case MotionEvent.ACTION_CANCEL:
                for(int i = 0; i < event.getPointerCount(); i++) {
                    send(ACTION_CANCEL, event, i, width, height, location);
                }
                break;
            default:
                break;
        }
    }

    private static void send(int type, MotionEvent event, int index, int width, int height, int[] surfaceLocation) {
        float x = (event.getX(index) + event.getRawX() - event.getX()) - surfaceLocation[0];
        float y = (event.getY(index) + event.getRawY() - event.getY()) - surfaceLocation[1];
        nativeTouchEvent(type, event.getPointerId(index), x, y, width, height);
    }

    @SuppressWarnings("unused") // Called from native code on the game thread
    static void showKeyboard() {
        Activity activity = activityRef.get();
        TouchCharInput charInput = charInputRef.get();
        if(activity == null || charInput == null) return;
        activity.runOnUiThread(charInput::requestKeyboard);
    }

    private static native void nativeTouchEvent(int type, int pointerId, float x, float y, int width, int height);
}
