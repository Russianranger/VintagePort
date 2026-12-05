package git.artdeell.dnbootstrap;

import android.app.AlertDialog;
import android.os.Bundle;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.LinearLayout;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;

import androidx.appcompat.app.AppCompatActivity;

import java.io.IOException;
import java.util.ArrayList;
import java.util.EnumMap;
import java.util.List;

import git.artdeell.dnbootstrap.input.ControllerBindings;
import git.artdeell.dnbootstrap.input.ControllerBindings.Action;
import git.artdeell.dnbootstrap.input.ControllerBindings.Control;

public final class ControllerSettingsActivity extends AppCompatActivity {
    private ControllerBindings config;
    private boolean alt, options;
    private RadioGroup layers;
    private Button page, modifier, switchMode, deadZone, lookSpeed, cursorSpeed;
    private CheckBox swap, autoHide, invert;
    private ScrollView scroller;
    private LinearLayout bindingsPanel, optionsPanel;
    private final EnumMap<Control, Button> buttons = new EnumMap<>(Control.class);

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        setTitle("Controller settings");
        config = new ControllerBindings(this);
        alt = state != null && state.getBoolean("alt");
        options = state != null && state.getBoolean("options");

        LinearLayout screen = column(12);
        LinearLayout header = new LinearLayout(this);
        header.setGravity(Gravity.CENTER_VERTICAL);
        layers = new RadioGroup(this);
        layers.setOrientation(LinearLayout.HORIZONTAL);
        RadioButton mainTab = tab("Main");
        RadioButton altTab = tab("Alt");
        layers.check((alt ? altTab : mainTab).getId());
        layers.setOnCheckedChangeListener((group, id) -> {
            alt = id == altTab.getId();
            refresh();
        });
        header.addView(layers, new LinearLayout.LayoutParams(0, -2, 1));
        page = button(header, "", () -> showOptions(!options));
        button(header, "Done", this::finish);
        screen.addView(header);
        scroller = new ScrollView(this);
        LinearLayout content = column(0);
        bindingsPanel = column(0);
        optionsPanel = column(0);
        content.addView(bindingsPanel);
        content.addView(optionsPanel);
        scroller.addView(content);
        screen.addView(scroller, new LinearLayout.LayoutParams(-1, 0, 1));

        swap = check(bindingsPanel, "Swap sticks", () -> config.setSwapSticks(alt, swap.isChecked()));
        for (Control control : Control.values()) {
            Button binding = button(bindingsPanel, "", () -> {
                if (control == config.modifier()) chooseModifier();
                else chooseAction(control);
            });
            buttons.put(control, binding);
        }

        modifier = button(optionsPanel, "", this::chooseModifier);
        switchMode = button(optionsPanel, "", this::chooseSwitchMode);
        autoHide = check(optionsPanel, "Hide touch controls when using the controller",
                () -> config.setAutoHide(autoHide.isChecked()));
        invert = check(optionsPanel, "Invert vertical camera look", () -> config.setInvertY(invert.isChecked()));
        deadZone = button(optionsPanel, "", () -> percent("Stick dead zone", config.deadZone(), 5, 40, config::setDeadZone));
        lookSpeed = button(optionsPanel, "", () -> percent("Camera speed", config.lookSpeed(), 25, 200, config::setLookSpeed));
        cursorSpeed = button(optionsPanel, "", () -> percent("Menu cursor speed", config.cursorSpeed(), 25, 200, config::setCursorSpeed));
        button(optionsPanel, "Restore controller defaults", () -> new AlertDialog.Builder(this)
                .setTitle("Restore controller defaults?")
                .setMessage("Restore the Main and Alt bindings, layer switch, touch behavior and stick settings.")
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Restore", (dialog, which) -> change(config::reset)).show());

        setContentView(screen);
        showOptions(options);
        if (state != null) scroller.post(() -> scroller.scrollTo(0, state.getInt("scroll")));
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        state.putBoolean("alt", alt);
        state.putBoolean("options", options);
        state.putInt("scroll", scroller.getScrollY());
    }

    private void showOptions(boolean show) {
        options = show;
        page.setText(show ? "Bindings" : "Options");
        layers.setVisibility(show ? View.INVISIBLE : View.VISIBLE);
        bindingsPanel.setVisibility(show ? View.GONE : View.VISIBLE);
        optionsPanel.setVisibility(show ? View.VISIBLE : View.GONE);
        scroller.scrollTo(0, 0);
        refresh();
    }

    private void refresh() {
        String layer = alt ? "Alt" : "Main";
        swap.setText("Swap movement and camera sticks on " + layer);
        swap.setChecked(config.swapSticks(alt));
        for (Control control : Control.values()) {
            Action action = config.get(control, alt);
            String binding = action.label;
            if (action == Action.INHERIT) binding = "Main binding · " + config.get(control, false).label;
            if (control == config.modifier()) binding = "Layer switch · " + modeLabel();
            buttons.get(control).setText(control.label + "   ·   " + binding);
        }
        modifier.setText("Layer switch button   ·   " + config.modifier().label);
        switchMode.setText("Layer switch mode   ·   " + modeLabel());
        autoHide.setChecked(config.autoHide());
        invert.setChecked(config.invertY());
        deadZone.setText("Stick dead zone   ·   " + config.deadZone() + "%");
        lookSpeed.setText("Camera speed   ·   " + config.lookSpeed() + "%");
        cursorSpeed.setText("Menu cursor speed   ·   " + config.cursorSpeed() + "%");
    }

    private String modeLabel() { return config.holdAlt() ? "Hold for Alt" : "Tap to cycle"; }

    private void chooseModifier() {
        Control[] controls = Control.values();
        String[] labels = new String[controls.length];
        for (int i = 0; i < labels.length; i++) labels[i] = controls[i].label;
        new AlertDialog.Builder(this).setTitle("Layer switch button")
                .setSingleChoiceItems(labels, config.modifier().ordinal(), (dialog, index) -> {
                    dialog.dismiss();
                    change(() -> config.setModifier(controls[index]));
                }).setNegativeButton("Cancel", null).show();
    }

    private void chooseSwitchMode() {
        new AlertDialog.Builder(this).setTitle("Layer switch mode")
                .setSingleChoiceItems(new String[]{"Tap to cycle between Main and Alt", "Hold for Alt, release for Main"},
                        config.holdAlt() ? 1 : 0, (dialog, index) -> {
                    dialog.dismiss();
                    change(() -> config.setHoldAlt(index == 1));
                }).setNegativeButton("Cancel", null).show();
    }

    private void chooseAction(Control control) {
        List<Action> actions = new ArrayList<>();
        List<String> labels = new ArrayList<>();
        for (Action action : Action.values()) {
            if (action == Action.INHERIT && !alt) continue;
            actions.add(action);
            labels.add(action == Action.INHERIT ? action.label + " · " + config.get(control, false).label : action.label);
        }
        new AlertDialog.Builder(this).setTitle((alt ? "Alt" : "Main") + " · " + control.label)
                .setSingleChoiceItems(labels.toArray(new String[0]), actions.indexOf(config.get(control, alt)), (dialog, index) -> {
                    dialog.dismiss();
                    change(() -> config.bind(control, alt, actions.get(index)));
                }).setNegativeButton("Cancel", null).show();
    }

    private interface SetPercent { void set(int value); }

    private void percent(String title, int current, int min, int max, SetPercent setter) {
        LinearLayout panel = column(16);
        TextView value = new TextView(this);
        value.setGravity(Gravity.CENTER);
        value.setText(current + "%");
        panel.addView(value);
        SeekBar slider = new SeekBar(this);
        slider.setContentDescription(title);
        slider.setMax(max - min);
        slider.setKeyProgressIncrement(1);
        slider.setProgress(current - min);
        slider.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override public void onProgressChanged(SeekBar bar, int progress, boolean fromUser) {
                value.setText((min + progress) + "%");
            }
            @Override public void onStartTrackingTouch(SeekBar bar) {}
            @Override public void onStopTrackingTouch(SeekBar bar) {}
        });
        panel.addView(slider);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle(title).setView(panel)
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Apply", (d, which) -> change(() -> setter.set(min + slider.getProgress())))
                .create();
        dialog.setOnShowListener(d -> slider.requestFocus());
        dialog.show();
    }

    private void change(Runnable edit) {
        edit.run();
        try {
            config.save();
        } catch (IOException e) {
            config = new ControllerBindings(this);
            new AlertDialog.Builder(this).setTitle("Couldn’t save controller settings")
                    .setMessage(e.getLocalizedMessage()).setPositiveButton("Close", null).show();
        }
        refresh();
    }

    private LinearLayout column(int paddingDp) {
        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        int pad = Math.round(paddingDp * getResources().getDisplayMetrics().density);
        layout.setPadding(pad, pad, pad, pad);
        return layout;
    }

    private RadioButton tab(String label) {
        RadioButton tab = new RadioButton(this);
        tab.setId(View.generateViewId());
        tab.setText(label);
        layers.addView(tab);
        return tab;
    }

    private Button button(LinearLayout parent, String text, Runnable click) {
        Button view = new Button(this);
        view.setAllCaps(false);
        view.setText(text);
        view.setOnClickListener(v -> click.run());
        if (parent.getOrientation() == LinearLayout.VERTICAL)
            view.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        parent.addView(view);
        return view;
    }

    private CheckBox check(LinearLayout parent, String text, Runnable edit) {
        CheckBox view = new CheckBox(this);
        view.setText(text);
        view.setOnClickListener(v -> change(edit));
        parent.addView(view);
        return view;
    }
}
