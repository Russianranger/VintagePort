import git.artdeell.dnbootstrap.assets.ShaderCompatibility;
import java.io.File;

public class CheckShaders {
    public static void main(String[] args) throws Exception {
        File game = new File(args[0]);
        int count = ShaderCompatibility.apply(game, "test");
        if (count != Integer.parseInt(args[1]) || ShaderCompatibility.apply(game, "test") != 0) {
            throw new AssertionError("Unexpected number of patched shaders: " + count);
        }
    }
}
