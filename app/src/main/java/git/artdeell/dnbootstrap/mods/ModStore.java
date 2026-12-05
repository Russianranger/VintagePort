package git.artdeell.dnbootstrap.mods;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.json.JSONTokener;

import java.io.ByteArrayOutputStream;
import java.io.Closeable;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.RandomAccessFile;
import java.nio.channels.FileLock;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Enumeration;
import java.util.Iterator;
import java.util.HashSet;
import java.util.Set;
import java.util.List;
import java.util.Locale;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/** The user's mod directory and the same disabledMods list used by the game's Mod Manager. */
public final class ModStore {
    // Closing a second descriptor for the same inode can drop a process's POSIX file lock.
    private static final Set<File> heldHere = new HashSet<>();
    private final File home;
    private final File data;
    private final File mods;
    private final File settings;

    public ModStore(File home) {
        this.home = home;
        data = new File(home, ".config/VintagestoryData");
        mods = new File(data, "Mods");
        settings = new File(data, "clientsettings.json");
    }

    public static final class ProfileLock implements Closeable {
        private final RandomAccessFile file;
        private final FileLock lock;
        private final File key;
        private boolean closed;

        private ProfileLock(File key, RandomAccessFile file, FileLock lock) {
            this.key = key;
            this.file = file;
            this.lock = lock;
        }

        @Override
        public void close() throws IOException {
            synchronized (heldHere) {
                if (closed) return;
                closed = true;
                try {
                    try { lock.release(); }
                    finally { file.close(); }
                } finally {
                    heldHere.remove(key);
                }
            }
        }
    }

    /** Held by the game process for its lifetime, and briefly by the installer or mod manager. */
    public static ProfileLock lockProfile(File home) throws IOException {
        ensureDirectory(home);
        File key = new File(home, ".vintageport-profile.lock").getCanonicalFile();
        synchronized (heldHere) {
            if (!heldHere.contains(key)) {
                RandomAccessFile file = new RandomAccessFile(key, "rw");
                try {
                    FileLock lock = file.getChannel().tryLock();
                    if (lock != null) {
                        heldHere.add(key);
                        return new ProfileLock(key, file, lock);
                    }
                } catch (IOException | RuntimeException error) {
                    file.close();
                    throw error;
                }
                file.close();
            }
        }
        throw new IOException("This profile is in use. Close the game or wait for the import to finish.");
    }

    public static final class Mod {
        public final File source;
        public final String id;
        public final String name;
        public final String version;
        public final boolean enabled;
        public final String problem;

        private Mod(File source, String id, String name, String version, boolean enabled, String problem) {
            this.source = source;
            this.id = id;
            this.name = name;
            this.version = version;
            this.enabled = enabled;
            this.problem = problem;
        }

        private boolean matchesKey(String key) {
            return id.equalsIgnoreCase(key) || (id + "@" + version).equalsIgnoreCase(key);
        }
    }

    /** Caller can ask whether to replace this exact installed version, then retry. */
    public static final class ExistingMod extends IOException {
        public final Mod installed;
        public final Mod incoming;

        private ExistingMod(Mod installed, Mod incoming) {
            super(installed.name + " " + installed.version + " is already installed.");
            this.installed = installed;
            this.incoming = incoming;
        }
    }

    public List<Mod> list() throws IOException {
        try (ProfileLock ignored = lockProfile(home)) {
            return scan(new Settings());
        }
    }

    private List<Mod> scan(Settings config) throws IOException {
        List<Mod> result = new ArrayList<>();
        if (!mods.exists()) return result;
        File[] files = mods.listFiles();
        if (files == null) throw new IOException("Cannot read the Mods folder.");
        for (File file : files) {
            boolean directoryMod = file.isDirectory() && new File(file, "modinfo.json").isFile();
            if (!directoryMod && !(file.isFile() && file.getName().toLowerCase(Locale.ROOT).endsWith(".zip"))) continue;
            try {
                result.add(readMod(file, config));
            } catch (IOException error) {
                // Old launchers accepted arbitrary ZIPs. One invalid archive must not hide the rest.
                result.add(new Mod(file, "", file.getName(), "", false, error.getMessage()));
            }
        }
        Collections.sort(result, (left, right) -> left.name.compareToIgnoreCase(right.name));
        return result;
    }

    public void setEnabled(Mod selected, boolean enabled) throws IOException {
        try (ProfileLock ignored = lockProfile(home)) {
            Settings config = new Settings();
            Mod current = readMod(selected.source, config);
            if (!current.id.equals(selected.id) || !current.version.equals(selected.version)) {
                throw new IOException("The installed mod changed. Refresh the list and try again.");
            }
            if (current.enabled != enabled) {
                config.setEnabled(current, enabled);
                config.save();
            }
        }
    }

    /** Stages on the destination filesystem. The game never sees an unfinished or invalid ZIP. */
    public String install(InputStream archive, Mod replace) throws IOException {
        if (archive == null) throw new IOException("Cannot open the selected file.");
        try (ProfileLock ignored = lockProfile(home)) {
            ensureDirectory(mods);
            // The profile lock guarantees no live writer owns staging files left by process death.
            File[] interrupted = data.listFiles((dir, name) -> name.startsWith(".mod-import-") && name.endsWith(".tmp"));
            if (interrupted != null) {
                for (File file : interrupted) if (file.isFile()) file.delete();
            }
            File staged = File.createTempFile(".mod-import-", ".tmp", data);
            try {
                try (FileOutputStream out = new FileOutputStream(staged)) {
                    byte[] buffer = new byte[64 * 1024];
                    int count;
                    while ((count = archive.read(buffer)) != -1) out.write(buffer, 0, count);
                    out.getFD().sync();
                }
                Settings config = new Settings();
                Mod incoming = readMod(staged, config);
                if (isBundled(incoming.id)) throw new IOException("The game already supplies " + incoming.id + ".");
                Mod previous = null;
                for (Mod mod : scan(config)) {
                    if (!incoming.id.equalsIgnoreCase(mod.id)) continue;
                    if (previous != null || mod.source.isDirectory()) {
                        throw new IOException("Another copy of " + incoming.id + " exists in Mods. Resolve it before importing.");
                    }
                    previous = mod;
                }
                File target = new File(mods, incoming.id + ".zip");
                if (previous == null) {
                    if (replace != null || target.exists()) throw new IOException("The mod folder changed. Refresh and try again.");
                } else {
                    if (replace == null) throw new ExistingMod(previous, incoming);
                    if (!previous.source.equals(replace.source) || !previous.version.equals(replace.version)
                            || !previous.id.equals(replace.id)) {
                        throw new IOException("The installed mod changed. Refresh and try again.");
                    }
                    target = previous.source;
                    // Preserve the previous toggle when updating versions. Retaining the old key also
                    // leaves the old archive in its original state if the final rename fails.
                    if (!incoming.version.equals(previous.version) && incoming.enabled != previous.enabled) {
                        config.setEnabled(incoming, previous.enabled);
                        config.save();
                    }
                }
                if (!staged.renameTo(target)) throw new IOException("Could not install " + incoming.name + ".");
                return incoming.name + " " + incoming.version;
            } finally {
                if (staged.exists()) staged.delete();
            }
        }
    }

    private static boolean isBundled(String id) {
        return id.equals("game") || id.equals("survival") || id.equals("creative") || id.equals("essentials") || id.equals("touchcontroller");
    }

    private static void ensureDirectory(File directory) throws IOException {
        if (!directory.isDirectory() && !directory.mkdirs() && !directory.isDirectory()) {
            throw new IOException("Cannot create " + directory.getName() + " folder.");
        }
    }

    private static Mod readMod(File file, Settings config) throws IOException {
        String json;
        if (file.isDirectory()) {
            try (InputStream in = new FileInputStream(new File(file, "modinfo.json"))) {
                json = readText(in, 1024 * 1024);
            }
        } else {
            try (ZipFile zip = new ZipFile(file)) {
                ZipEntry manifest = null;
                Enumeration<? extends ZipEntry> entries = zip.entries();
                while (entries.hasMoreElements()) {
                    ZipEntry entry = entries.nextElement();
                    String path = entry.getName().replace('\\', '/');
                    if (path.startsWith("/") || (path.length() > 1 && path.charAt(1) == ':') || ("/" + path + "/").contains("/../")) {
                        throw new IOException("The ZIP contains an invalid path.");
                    }
                    if ("modinfo.json".equalsIgnoreCase(path)) {
                        if (manifest != null) throw new IOException("The ZIP contains multiple modinfo.json files at its root.");
                        manifest = entry;
                    }
                }
                if (manifest == null || manifest.isDirectory()) throw new IOException("The ZIP must contain modinfo.json at its root.");
                try (InputStream in = zip.getInputStream(manifest)) {
                    json = readText(in, 1024 * 1024);
                }
            }
        }
        try {
            JSONObject info = parseObject(json);
            String name = info.getString(key(info, "name")).trim();
            String type = info.getString(key(info, "type")).trim().toLowerCase(Locale.ROOT);
            // Older tools emitted EnumModType as 0 (theme), 1 (content), or 2 (code).
            if (name.isEmpty() || !type.matches("content|theme|code|[012]")) {
                throw new IOException("modinfo.json needs a name and a content, theme, or code type.");
            }
            String idKey = key(info, "modid");
            // The game derives a missing ID from the ASCII letters and digits in the display name.
            String id = info.isNull(idKey) ? name.replaceAll("[^A-Za-z0-9]", "").toLowerCase(Locale.ROOT)
                    : info.getString(idKey);
            if (!id.matches("[a-z][a-z0-9]*")) throw new IOException("Invalid Vintage Story mod ID.");
            String versionKey = key(info, "version");
            String version = info.isNull(versionKey) ? "" : info.getString(versionKey).trim();
            boolean enabled = config.isEnabled(id, version);
            return new Mod(file, id, name, version, enabled, null);
        } catch (JSONException error) {
            throw new IOException("Invalid modinfo.json: " + error.getMessage(), error);
        }
    }

    private static String readText(InputStream in, int maxBytes) throws IOException {
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = in.read(buffer)) != -1) {
            if (count > maxBytes - bytes.size()) throw new IOException("The JSON file is too large.");
            bytes.write(buffer, 0, count);
        }
        String text = bytes.toString("UTF-8");
        return text.startsWith("\ufeff") ? text.substring(1) : text;
    }

    private static JSONObject parseObject(String text) throws JSONException {
        JSONTokener tokens = new JSONTokener(text);
        Object value = tokens.nextValue();
        if (!(value instanceof JSONObject) || tokens.nextClean() != 0) throw new JSONException("Expected a single JSON object.");
        return (JSONObject) value;
    }

    private static String key(JSONObject object, String name) {
        if (object.has(name)) return name;
        Iterator<?> keys = object.keys();
        while (keys.hasNext()) {
            String possible = (String) keys.next();
            if (possible.equalsIgnoreCase(name)) return possible;
        }
        return name;
    }

    private final class Settings {
        private final JSONObject root;
        private final JSONObject lists;
        private final String disabledKey;
        private JSONArray disabled;

        Settings() throws IOException {
            String text = "{}";
            if (settings.exists()) {
                try (InputStream in = new FileInputStream(settings)) {
                    text = readText(in, 16 * 1024 * 1024);
                }
            }
            try {
                root = parseObject(text);
                String listKey = key(root, "stringListSettings");
                lists = root.isNull(listKey) ? new JSONObject() : root.getJSONObject(listKey);
                root.put(listKey, lists);
                disabledKey = key(lists, "disabledMods");
                disabled = lists.isNull(disabledKey) ? new JSONArray() : lists.getJSONArray(disabledKey);
            } catch (JSONException error) {
                throw new IOException("Cannot read the game's clientsettings.json. Your settings were preserved.", error);
            }
        }

        boolean isEnabled(String id, String version) {
            for (int i = 0; i < disabled.length(); i++) {
                String entry = disabled.optString(i);
                if (id.equalsIgnoreCase(entry) || (id + "@" + version).equalsIgnoreCase(entry)) return false;
            }
            return true;
        }

        void setEnabled(Mod mod, boolean enable) throws IOException {
            try {
                if (enable) {
                    JSONArray kept = new JSONArray();
                    for (int i = 0; i < disabled.length(); i++) {
                        if (!mod.matchesKey(disabled.optString(i))) kept.put(disabled.get(i));
                    }
                    disabled = kept;
                } else {
                    disabled.put(mod.id + "@" + mod.version);
                }
                lists.put(disabledKey, disabled);
            } catch (JSONException error) {
                throw new IOException("Cannot update disabled mods.", error);
            }
        }

        void save() throws IOException {
            ensureDirectory(data);
            File temp = File.createTempFile(".mod-settings-", ".tmp", data);
            try {
                try (FileOutputStream out = new FileOutputStream(temp)) {
                    out.write(root.toString().getBytes(StandardCharsets.UTF_8));
                    out.getFD().sync();
                }
                if (!temp.renameTo(settings)) throw new IOException("Could not save mod settings.");
            } finally {
                if (temp.exists()) temp.delete();
            }
        }
    }
}
