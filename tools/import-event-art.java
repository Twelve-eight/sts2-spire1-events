import java.awt.image.BufferedImage;
import java.io.InputStream;
import java.io.OutputStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;
import javax.imageio.ImageIO;
import javax.imageio.ImageReader;
import javax.imageio.stream.ImageInputStream;

// Run by the main session with the installed game JAR on the classpath. TextureAtlasData
// is the original libGDX parser used by AbstractPower, not a replacement atlas parser.
class ImportEventArt {
    private static final Path BASE = Path.of("G:/tmp/sts2-113-20261113/events-split/private-art").toAbsolutePath().normalize();
    private static final long MAX_PIXELS = 16777216L;

    private record Atlas(Object data, Map<Object, Path> pages) {}
    private record Crop(String name, Path page, int x, int y, int width, int height,
                        int originalWidth, int originalHeight, int offsetX, int offsetY, boolean rotated) {}

    private static Object value(Object object, String field) throws ReflectiveOperationException {
        Field f = object.getClass().getField(field);
        return f.get(object);
    }

    private static int integer(Object object, String field) throws ReflectiveOperationException {
        Object v = value(object, field);
        if (!(v instanceof Number n) || !Double.isFinite(n.doubleValue()) || n.doubleValue() != n.intValue()) {
            throw new IllegalStateException("ATLAS-NONINTEGER: " + field);
        }
        return n.intValue();
    }

    private static void noLinks(Path path) throws Exception {
        for (Path p = path.toAbsolutePath().normalize(); p != null; p = p.getParent()) {
            if (Files.exists(p, LinkOption.NOFOLLOW_LINKS) && Files.isSymbolicLink(p)) {
                throw new IllegalStateException("PATH-LINK-DENY: " + p);
            }
        }
    }

    private static Path inside(Path base, Path path) throws Exception {
        Path p = path.toAbsolutePath().normalize();
        if (!p.startsWith(base.toAbsolutePath().normalize())) {
            throw new IllegalStateException("PATH-OUTSIDE: " + p);
        }
        noLinks(p);
        return p;
    }

    private static String sha256(Path path) throws Exception {
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        byte[] buffer = new byte[32768];
        try (InputStream in = Files.newInputStream(path)) {
            for (int n; (n = in.read(buffer)) != -1;) digest.update(buffer, 0, n);
        }
        return java.util.HexFormat.of().formatHex(digest.digest());
    }

    private static Atlas readAtlas(Path atlasFile, Path permittedPages, boolean requirePages) throws Exception {
        if (!Files.isRegularFile(atlasFile, LinkOption.NOFOLLOW_LINKS)) {
            throw new IllegalStateException("ATLAS-MISSING: " + atlasFile);
        }
        Class<?> fileHandle = Class.forName("com.badlogic.gdx.files.FileHandle");
        Class<?> atlasData = Class.forName("com.badlogic.gdx.graphics.g2d.TextureAtlas$TextureAtlasData");
        Constructor<?> fileConstructor = fileHandle.getConstructor(String.class);
        Object atlas = fileConstructor.newInstance(atlasFile.toString());
        Object directory = fileConstructor.newInstance(atlasFile.getParent().toString());
        Object data = atlasData.getConstructor(fileHandle, fileHandle, boolean.class).newInstance(atlas, directory, false);
        Object pageArray = atlasData.getMethod("getPages").invoke(data);
        if (!(pageArray instanceof Iterable<?> iterable)) throw new IllegalStateException("ATLAS-PAGES-NOT-ITERABLE");
        Map<Object, Path> pages = new IdentityHashMap<>();
        for (Object page : iterable) {
            Object textureFile = value(page, "textureFile");
            String raw = (String) fileHandle.getMethod("path").invoke(textureFile);
            Path file = inside(permittedPages, Path.of(raw));
            if (requirePages && !Files.isRegularFile(file, LinkOption.NOFOLLOW_LINKS)) throw new IllegalStateException("ATLAS-PAGE-MISSING: " + file);
            if (pages.put(page, file) != null || pages.size() > 32) throw new IllegalStateException("ATLAS-PAGES-DENY");
        }
        if (pages.isEmpty()) throw new IllegalStateException("ATLAS-NO-PAGES");
        return new Atlas(data, pages);
    }

    private static Map<String, Set<String>> readPageList(Path stage, Path source) throws Exception {
        Path file = inside(stage, stage.resolve("atlas-pages.tsv"));
        if (!Files.isRegularFile(file, LinkOption.NOFOLLOW_LINKS) || Files.size(file) > 32768)
            throw new IllegalStateException("ATLAS-PAGE-LIST-MISSING-OR-TOO-LARGE");
        Map<String, Set<String>> expected = Map.of("power", new TreeSet<>(), "card", new TreeSet<>());
        for (String line : Files.readAllLines(file, StandardCharsets.UTF_8)) {
            String[] parts = line.split("\\t", -1);
            if (parts.length != 2 || !expected.containsKey(parts[0])) throw new IllegalStateException("ATLAS-PAGE-LIST-INVALID");
            String prefix = switch (parts[0]) {
                case "power" -> "powers/";
                case "card" -> "cards/";
                default -> throw new IllegalStateException("ATLAS-PAGE-LIST-KIND");
            };
            if (!parts[1].startsWith(prefix) || !parts[1].matches("[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*"))
                throw new IllegalStateException("ATLAS-PAGE-LIST-PATH: " + parts[1]);
            Path page = inside(source, source.resolve(parts[1]));
            if (!Files.isRegularFile(page, LinkOption.NOFOLLOW_LINKS) || !expected.get(parts[0]).add(parts[1]))
                throw new IllegalStateException("ATLAS-PAGE-LIST-MISSING-OR-DUPLICATE: " + parts[1]);
        }
        for (Set<String> pages : expected.values()) if (pages.isEmpty() || pages.size() > 32)
            throw new IllegalStateException("ATLAS-PAGE-LIST-COUNT-DENY");
        return expected;
    }

    private static Set<String> pageNames(Atlas atlas, Path source) {
        Set<String> canonical = new TreeSet<>();
        for (Path page : atlas.pages().values()) {
            String name = source.relativize(page).toString().replace('\\', '/');
            if (!name.matches("[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*") || !name.matches("(?i).*\\.(png|jpe?g)$"))
                throw new IllegalStateException("ATLAS-PAGE-NAME-DENY: " + name);
            if (!canonical.add(name)) throw new IllegalStateException("ATLAS-CANONICAL-PAGE-DUPLICATE: " + name);
        }
        return canonical;
    }

    private static Set<String> verifyPages(String kind, Atlas atlas, Path source, Set<String> expected) {
        Set<String> canonical = pageNames(atlas, source);
        if (!canonical.equals(expected)) throw new IllegalStateException("ATLAS-PAGE-SET-MISMATCH: " + kind + " canonical=" + canonical + " extracted=" + expected);
        return canonical;
    }

    private static void discover(Path stage) throws Exception {
        Path prepare = inside(stage, stage.resolve("prepare"));
        Path source = inside(prepare, prepare.resolve("source"));
        Path list = inside(prepare, prepare.resolve("atlas-pages.tsv"));
        Path prepareReceipt = inside(prepare, prepare.resolve("prepare-receipt.json"));
        if (!Files.isRegularFile(prepareReceipt, LinkOption.NOFOLLOW_LINKS)) throw new IllegalStateException("PREPARE-RECEIPT-MISSING");
        if (Files.size(prepareReceipt) > 1048576) throw new IllegalStateException("PREPARE-RECEIPT-TOO-LARGE");
        if (!Files.readString(prepareReceipt, StandardCharsets.UTF_8)
                .matches("(?s).*\"Schema\"\\s*:\\s*\"Spire1Events\\.AtlasPrepare\\.v2\".*"))
            throw new IllegalStateException("PREPARE-RECEIPT-SCHEMA-DENY");
        Path powerDir = inside(source, source.resolve("powers"));
        Path cardDir = inside(source, source.resolve("cards"));
        Atlas power = readAtlas(powerDir.resolve("powers.atlas"), powerDir, false);
        Atlas cards = readAtlas(cardDir.resolve("cards.atlas"), cardDir, false);
        List<String> lines = new ArrayList<>();
        for (String name : pageNames(power, source)) lines.add("power\t" + name);
        for (String name : pageNames(cards, source)) lines.add("card\t" + name);
        Files.writeString(list, String.join("\n", lines) + "\n", StandardCharsets.UTF_8, StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE);
        System.out.println("ATLAS-DISCOVERED reader=com.badlogic.gdx.graphics.g2d.TextureAtlas$TextureAtlasData pages=" + lines.size() + " list=" + list);
    }

    private static String jsonNames(Set<String> names) {
        List<String> quoted = new ArrayList<>();
        for (String name : names) quoted.add("\"" + escape(name) + "\"");
        return "[" + String.join(",", quoted) + "]";
    }

    private static Crop findRegion(Atlas atlas, String name) throws Exception {
        Object regionArray = atlas.data().getClass().getMethod("getRegions").invoke(atlas.data());
        if (!(regionArray instanceof Iterable<?> iterable)) throw new IllegalStateException("ATLAS-REGIONS-NOT-ITERABLE");
        Crop found = null;
        for (Object region : iterable) {
            if (!name.equals(value(region, "name"))) continue;
            if (found != null) throw new IllegalStateException("ATLAS-REGION-DUPLICATE: " + name);
            Path page = atlas.pages().get(value(region, "page"));
            if (page == null) throw new IllegalStateException("ATLAS-REGION-PAGE-MISSING: " + name);
            found = new Crop(name, page, integer(region, "left"), integer(region, "top"),
                    integer(region, "width"), integer(region, "height"),
                    integer(region, "originalWidth"), integer(region, "originalHeight"),
                    integer(region, "offsetX"), integer(region, "offsetY"),
                    (Boolean) value(region, "rotate"));
        }
        if (found == null) throw new IllegalStateException("ATLAS-REGION-MISSING: " + name);
        return found;
    }

    private static BufferedImage loadPng(Path file) throws Exception {
        try (ImageInputStream stream = ImageIO.createImageInputStream(file.toFile())) {
            if (stream == null) throw new IllegalStateException("IMAGE-OPEN-FAILED: " + file);
            var readers = ImageIO.getImageReaders(stream);
            if (!readers.hasNext()) throw new IllegalStateException("IMAGE-DECODER-MISSING: " + file);
            ImageReader reader = readers.next();
            try {
                reader.setInput(stream, true, true);
                int width = reader.getWidth(0), height = reader.getHeight(0);
                if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || (long) width * height > MAX_PIXELS)
                    throw new IllegalStateException("IMAGE-DIMENSIONS-DENY: " + file);
                BufferedImage image = reader.read(0);
                if (image == null) throw new IllegalStateException("IMAGE-DECODE-FAILED: " + file);
                return image;
            } finally { reader.dispose(); }
        }
    }

    private static String escape(String s) {
        return s.replace("\\", "\\\\").replace("\"", "\\\"");
    }

    private static String crop(Path stage, Crop crop, Path destination) throws Exception {
        if (crop.rotated()) {
            // Rotated page conventions must first be established against the installed libGDX
            // producer and an independent image control; never emit a guessed orientation.
            throw new IllegalStateException("ATLAS-ROTATED-REGION-UNSUPPORTED: " + crop.name());
        }
        if (crop.x() < 0 || crop.y() < 0 || crop.width() <= 0 || crop.height() <= 0 ||
            crop.originalWidth() <= 0 || crop.originalHeight() <= 0 ||
            crop.originalWidth() > 8192 || crop.originalHeight() > 8192 ||
            (long) crop.originalWidth() * crop.originalHeight() > MAX_PIXELS ||
            crop.offsetX() < 0 || crop.offsetY() < 0 ||
            (long) crop.offsetX() + crop.width() > crop.originalWidth() ||
            (long) crop.offsetY() + crop.height() > crop.originalHeight()) {
            throw new IllegalStateException("ATLAS-REGION-BOUNDS-DENY: " + crop.name());
        }
        BufferedImage page = loadPng(crop.page());
        if ((long) crop.x() + crop.width() > page.getWidth() || (long) crop.y() + crop.height() > page.getHeight())
            throw new IllegalStateException("ATLAS-PAGE-BOUNDS-DENY: " + crop.name());
        BufferedImage output = new BufferedImage(crop.width(), crop.height(), BufferedImage.TYPE_INT_ARGB);
        int nonTransparent = 0;
        for (int y = 0; y < crop.height(); y++) {
            for (int x = 0; x < crop.width(); x++) {
                int pixel = page.getRGB(crop.x() + x, crop.y() + y);
                output.setRGB(x, y, pixel);
                if ((pixel >>> 24) != 0) nonTransparent++;
            }
        }
        if (nonTransparent == 0) throw new IllegalStateException("ATLAS-EMPTY-REGION: " + crop.name());
        inside(stage, destination);
        Files.createDirectories(destination.getParent());
        noLinks(destination);
        try (OutputStream out = Files.newOutputStream(destination, StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE)) {
            if (!ImageIO.write(output, "png", out)) throw new IllegalStateException("PNG-ENCODER-MISSING");
        }
        return "{\"region\":\"" + escape(crop.name()) + "\",\"page\":\"" + escape(stage.relativize(crop.page()).toString().replace('\\', '/')) +
                "\",\"pageSha256\":\"" + sha256(crop.page()) + "\",\"x\":" + crop.x() + ",\"y\":" + crop.y() +
                ",\"width\":" + crop.width() + ",\"height\":" + crop.height() + ",\"originalWidth\":" + crop.originalWidth() +
                ",\"originalHeight\":" + crop.originalHeight() + ",\"offsetX\":" + crop.offsetX() + ",\"offsetY\":" + crop.offsetY() +
                ",\"rotated\":false,\"output\":\"" + escape(stage.relativize(destination).toString().replace('\\', '/')) +
                "\",\"outputSha256\":\"" + sha256(destination) + "\"}";
    }

    public static void main(String[] args) throws Exception {
        Locale.setDefault(Locale.ROOT);
        if (args.length == 2 && "discover".equals(args[0])) {
            discover(inside(BASE, Path.of(args[1])));
            return;
        }
        if (args.length != 1) throw new IllegalArgumentException("Usage: import-event-art.java [discover] <private-stage-root>");
        Path stage = inside(BASE, Path.of(args[0]));
        Path source = inside(stage, stage.resolve("source"));
        Path pack = inside(stage, stage.resolve("pack/Spire1Events"));
        Path receipt = inside(stage, stage.resolve("atlas-receipt.json"));
        Path importReceipt = inside(stage, stage.resolve("import-receipt.json"));
        if (!Files.isRegularFile(importReceipt, LinkOption.NOFOLLOW_LINKS)) throw new IllegalStateException("IMPORT-RECEIPT-MISSING");
        if (Files.size(importReceipt) > 1048576) throw new IllegalStateException("IMPORT-RECEIPT-TOO-LARGE");
        if (!Files.readString(importReceipt, StandardCharsets.UTF_8)
                .matches("(?s).*\"Schema\"\\s*:\\s*\"Spire1Events\\.ArtImportReceipt\\.v2\".*"))
            throw new IllegalStateException("IMPORT-RECEIPT-SCHEMA-DENY");
        if (Files.exists(receipt)) throw new IllegalStateException("RECEIPT-ALREADY-EXISTS: " + receipt);

        Map<String, Set<String>> expectedPages = readPageList(stage, source);
        Path powerDir = inside(source, source.resolve("powers"));
        Path powerAtlas = inside(powerDir, powerDir.resolve("powers.atlas"));
        Atlas power = readAtlas(powerAtlas, powerDir, true);
        Set<String> powerPageNames = verifyPages("power", power, source, expectedPages.get("power"));
        Path cardDir = inside(source, source.resolve("cards"));
        Path cardAtlas = inside(cardDir, cardDir.resolve("cards.atlas"));
        Atlas cards = readAtlas(cardAtlas, cardDir, true);
        Set<String> cardPageNames = verifyPages("card", cards, source, expectedPages.get("card"));
        Crop small = findRegion(power, "48/flex");
        Crop large = findRegion(power, "128/flex");
        Crop jax = findRegion(cards, "colorless/skill/jax");
        if (small.rotated() || large.rotated() || jax.rotated()) throw new IllegalStateException("ATLAS-ROTATED-REGION-UNSUPPORTED");
        List<String> results = new ArrayList<>();
        results.add(crop(stage, small, pack.resolve("images/powers/flex.png")));
        results.add(crop(stage, large, pack.resolve("images/powers/big/flex.png")));
        results.add(crop(stage, jax, pack.resolve("images/card_portraits/jax-small.png")));
        String body = "{\"schema\":\"Spire1Events.AtlasReceipt.v2\",\"reader\":\"com.badlogic.gdx.graphics.g2d.TextureAtlas$TextureAtlasData\"," +
                "\"powerAtlasSha256\":\"" + sha256(powerAtlas) + "\",\"cardAtlasSha256\":\"" + sha256(cardAtlas) +
                "\",\"pageListSha256\":\"" + sha256(stage.resolve("atlas-pages.tsv")) +
                "\",\"powerPageCount\":" + power.pages().size() + "\",\"cardPageCount\":" + cards.pages().size() +
                "\",\"powerPages\":" + jsonNames(powerPageNames) + ",\"cardPages\":" + jsonNames(cardPageNames) +
                ",\"regions\":[" + String.join(",", results) + "]}";
        Files.writeString(receipt, body, StandardCharsets.UTF_8, StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE);
        System.out.println("ATLAS-OK powerPages=" + power.pages().size() + " cardPages=" + cards.pages().size() + " regions=3 receipt=" + receipt);
    }
}
