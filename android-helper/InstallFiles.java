package io.github.ydxfkbg1630.spirepilot;

import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.*;
import java.util.*;
import java.util.function.BooleanSupplier;

/** Install to a fresh directory, then retire only files matching a shipped manifest. */
final class InstallFiles {
    static void clearStaging(File dir) throws IOException {
        if (Files.isSymbolicLink(dir.toPath())) {
            Files.delete(dir.toPath());
            return;
        }
        if (!dir.exists()) return;
        File[] items = dir.listFiles();
        if (items != null) for (File item : items) clearStaging(item);
        Files.delete(dir.toPath());
    }

    static File activate(File staging, File live, File repair) throws IOException {
        if (!new File(staging, ".ready").isFile() || Files.isSymbolicLink(staging.toPath()))
            throw new IOException("请重新准备推理资源");
        if (Files.isSymbolicLink(live.toPath())) throw new IOException("请检查推理资源目录");
        File backup = repair;
        if (live.exists()) {
            for (int i = 1; backup.exists(); i++) backup = new File(repair + "-" + i);
            if (!live.renameTo(backup)) throw new IOException("请检查当前资源目录");
        } else backup = null;
        if (!staging.renameTo(live)) {
            if (backup != null && !backup.renameTo(live)) throw new IOException("请重启助手以继续更新");
            throw new IOException("请检查手机存储空间");
        }
        return backup;
    }

    static void retire(File root, InputStream inventory, BooleanSupplier stop) throws IOException {
        if (!root.isDirectory() || Files.isSymbolicLink(root.toPath())) return;
        root = root.getCanonicalFile();
        String prefix = root.getPath() + File.separator;
        MessageDigest sha;
        try { sha = MessageDigest.getInstance("SHA-256"); }
        catch (NoSuchAlgorithmException ex) { throw new IOException(ex); }
        byte[] buf = new byte[131072];
        Set<File> dirs = new LinkedHashSet<>();
        try (BufferedReader in = new BufferedReader(new InputStreamReader(inventory,StandardCharsets.UTF_8))) {
            for (String line; (line = in.readLine()) != null; ) {
                if (stop.getAsBoolean()) return;
                String[] parts = line.split("\t",3);
                if (parts.length != 3 || parts[1].length() != 64) throw new IOException("请检查资源清单");
                File item = new File(root,parts[2]);
                if (!item.isFile() || item.length() != Long.parseLong(parts[0])) continue;
                String real = item.getCanonicalPath();
                if (!real.startsWith(prefix) || !real.equals(item.getPath()) ||
                        Files.isSymbolicLink(item.toPath())) continue;
                sha.reset();
                try (InputStream src = new FileInputStream(item)) {
                    int n;
                    while ((n = src.read(buf)) != -1) {
                        if (stop.getAsBoolean()) return;
                        sha.update(buf,0,n);
                    }
                }
                if (!sameDigest(sha.digest(),parts[1])) continue;
                Files.deleteIfExists(item.toPath());
                for (File d = item.getParentFile(); !d.equals(root); d = d.getParentFile()) dirs.add(d);
            }
        }
        List<File> empty = new ArrayList<>(dirs);
        empty.sort((a,b)->Integer.compare(b.getPath().length(),a.getPath().length()));
        for (File d : empty) d.delete(); // empty shipped directories only
        root.delete();
    }

    private static boolean sameDigest(byte[] digest,String expected) {
        for (int i = 0; i < digest.length; i++) {
            if (Character.digit(expected.charAt(i*2), 16) != ((digest[i] & 255) >>> 4)
                    || Character.digit(expected.charAt(i*2+1),16) != (digest[i] & 15)) return false;
        }
        return true;
    }
}
