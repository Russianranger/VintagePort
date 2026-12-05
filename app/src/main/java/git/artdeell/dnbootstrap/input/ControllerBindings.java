package git.artdeell.dnbootstrap.input;

import android.content.Context;
import android.util.AtomicFile;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

/** The launcher writes this file. The isolated game process reads a fresh snapshot. */
public final class ControllerBindings {
    public enum Action {
        INHERIT("Use Main binding"), NONE("Unassigned"), KEYBOARD("Show Android keyboard"),
        JUMP_CONFIRM("Jump / click in menus"), SNEAK_BACK("Sneak / back in menus"),
        ATTACK("Attack / left click"), USE("Interact / right click"),
        PREVIOUS("Previous slot / scroll up"), NEXT("Next slot / scroll down"),
        JUMP("Jump (Space)", 32), SPRINT("Sprint / Ctrl-click", 341),
        SNEAK("Sneak / Shift-click", 340), INVENTORY("Inventory / crafting (E)", 'E'),
        TOOL_MODE("Tool mode (F)", 'F'), HANDBOOK("Handbook (H)", 'H'),
        MAP("Map (M)", 'M'), CHARACTER("Character (C)", 'C'), JOURNAL("Journal (J)", 'J'),
        CHAT("Chat (T)", 'T'), DROP("Drop (Q)", 'Q'), SIT("Sit (G)", 'G'),
        ESCAPE("Back / pause (Esc)", 256), ENTER("Enter", 257), TAB("Tab", 258),
        SLOT1("Hotbar 1", '1'), SLOT2("Hotbar 2", '2'), SLOT3("Hotbar 3", '3'),
        SLOT4("Hotbar 4", '4'), SLOT5("Hotbar 5", '5'), SLOT6("Hotbar 6", '6'),
        SLOT7("Hotbar 7", '7'), SLOT8("Hotbar 8", '8'), SLOT9("Hotbar 9", '9'),
        SLOT0("Hotbar 0", '0');

        public final String label;
        final int key;
        Action(String label) { this(label, -1); }
        Action(String label, int key) { this.label = label; this.key = key; }
    }

    public enum Control {
        A("A", Action.JUMP_CONFIRM), B("B", Action.SNEAK_BACK), X("X", Action.TOOL_MODE),
        Y("Y", Action.INVENTORY), LB("LB / L1", Action.USE), RB("RB / R1", Action.NEXT),
        LT("LT / L2", Action.PREVIOUS), RT("RT / R2", Action.ATTACK),
        L3("Left stick press", Action.SPRINT), R3("Right stick press", Action.CHARACTER),
        SELECT("Select / View", Action.HANDBOOK), START("Start / Menu", Action.ESCAPE),
        UP("D-pad up", Action.MAP), DOWN("D-pad down", Action.SIT),
        LEFT("D-pad left", Action.PREVIOUS), RIGHT("D-pad right", Action.NEXT);

        public final String label;
        final Action defaultAction;
        Control(String label, Action defaultAction) { this.label = label; this.defaultAction = defaultAction; }
    }

    private final AtomicFile file;
    private JSONObject data;

    public ControllerBindings(Context context) {
        file = new AtomicFile(new File(context.getFilesDir(), "controller-bindings.json"));
        try {
            data = new JSONObject(new String(file.readFully(), StandardCharsets.UTF_8));
        } catch (FileNotFoundException e) {
            data = new JSONObject();
        } catch (IOException | JSONException e) {
            android.util.Log.w("ControllerBindings", "Cannot read controller settings", e);
            data = new JSONObject();
        }
    }

    public Action get(Control control, boolean alt) {
        Action fallback = control.defaultAction;
        if (alt) {
            switch (control) {
                case B: fallback = Action.SNEAK; break;
                case SELECT: fallback = Action.KEYBOARD; break;
                case X: fallback = Action.HANDBOOK; break;
                case Y: fallback = Action.CHARACTER; break;
                case UP: fallback = Action.JOURNAL; break;
                case DOWN: fallback = Action.DROP; break;
                default: fallback = Action.INHERIT;
            }
        }
        try { return Action.valueOf(data.optString(key(control, alt), fallback.name())); }
        catch (IllegalArgumentException e) { return fallback; }
    }

    public Control modifier() {
        try { return Control.valueOf(data.optString("modifier", "LT")); }
        catch (IllegalArgumentException e) { return Control.LT; }
    }

    public boolean holdAlt() { return data.optBoolean("holdAlt", false); }
    public boolean autoHide() { return data.optBoolean("autoHide", true); }
    public boolean invertY() { return data.optBoolean("invertY", false); }
    public boolean swapSticks(boolean alt) { return data.optBoolean(alt ? "swapAlt" : "swapMain", false); }
    public int lookSpeed() { return bounded("lookSpeed", 100, 25, 200); }
    public int cursorSpeed() { return bounded("cursorSpeed", 100, 25, 200); }
    public int deadZone() { return bounded("deadZone", 18, 5, 40); }

    private int bounded(String key, int fallback, int min, int max) {
        return Math.max(min, Math.min(max, data.optInt(key, fallback)));
    }

    private static String key(Control c, boolean alt) { return (alt ? "alt." : "main.") + c.name(); }
    public void bind(Control c, boolean alt, Action a) { put(key(c, alt), a.name()); }
    public void setModifier(Control c) { put("modifier", c.name()); }
    public void setHoldAlt(boolean value) { put("holdAlt", value); }
    public void setAutoHide(boolean value) { put("autoHide", value); }
    public void setInvertY(boolean value) { put("invertY", value); }
    public void setSwapSticks(boolean alt, boolean value) { put(alt ? "swapAlt" : "swapMain", value); }
    public void setLookSpeed(int value) { put("lookSpeed", value); }
    public void setCursorSpeed(int value) { put("cursorSpeed", value); }
    public void setDeadZone(int value) { put("deadZone", value); }

    private void put(String name, Object value) {
        try { data.put(name, value); }
        catch (JSONException e) { throw new IllegalArgumentException(e); }
    }
    public void reset() { data = new JSONObject(); }

    public void save() throws IOException {
        FileOutputStream out = file.startWrite();
        try {
            out.write(data.toString().getBytes(StandardCharsets.UTF_8));
            file.finishWrite(out);
        } catch (IOException e) {
            file.failWrite(out);
            throw e;
        }
    }
}
