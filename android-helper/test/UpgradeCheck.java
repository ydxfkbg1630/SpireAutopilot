package io.github.ydxfkbg1630.spirepilot;
import java.io.*;
import java.nio.file.*;
import java.util.zip.*;
import java.util.concurrent.atomic.AtomicBoolean;
public final class UpgradeCheck {
    static void verify(boolean ok,String key){if(!ok)throw new AssertionError(key);}
    public static void main(String[] args)throws Exception{
        Path root=Files.createTempDirectory(Paths.get("out"),"upgrade-");
        Path old=root.resolve("pilot-"+Payload.PREVIOUS),cur=root.resolve("pilot-"+Payload.HASH),tmp=root.resolve("pilot-preparing"),repair=root.resolve("pilot-repair-"+Payload.HASH);
        String expired="models/DEFECT-s48d12-h15-v104813-ema.pt";
        try{
            try(ZipFile base=new ZipFile(args[0])){
                for(String name:new String[]{expired,"runtime/bin/python3","server/infer.py"}){
                    Path target=old.resolve(name);
                    Files.createDirectories(target.getParent());
                    try(InputStream in=base.getInputStream(base.getEntry(name))){Files.copy(in,target);}
                }
            }
            Files.createFile(old.resolve(".ready"));
            Path custom=old.resolve("models/handmade.pt"),edited=old.resolve("server/infer.py");
            Files.write(custom,new byte[]{42});
            try(RandomAccessFile f=new RandomAccessFile(edited.toFile(),"rw")){int first=f.read();f.seek(0);f.write(first^1);}
            long changed=Files.size(edited);
            Files.createDirectories(tmp);
            try{InstallFiles.activate(tmp.toFile(),cur.toFile(),repair.toFile());throw new AssertionError("early activation");}catch(IOException e){}
            verify(Files.exists(old.resolve(expired)),"retain old before activation");
            Files.createFile(tmp.resolve(".ready"));
            InstallFiles.activate(tmp.toFile(),cur.toFile(),repair.toFile());
            verify(Files.isRegularFile(cur.resolve(".ready")),"active");
            try(InputStream listing=Files.newInputStream(Paths.get("out/previous.tsv"))){
                InstallFiles.retire(old.toFile(),listing,()->true);
            }
            verify(Files.exists(old.resolve(expired)),"cancel before deletion");
            try(InputStream listing=Files.newInputStream(Paths.get("out/previous.tsv"))){
                InstallFiles.retire(old.toFile(),listing,()->false);
            }
            verify(!Files.exists(old.resolve(expired))&&!Files.exists(old.resolve("runtime/bin/python3"))&&!Files.exists(old.resolve(".ready")),"retire approved old content");
            verify(Files.readAllBytes(custom)[0]==42 && Files.size(edited)==changed,"preserve custom and same-size change");
            Files.write(cur.resolve("user"),new byte[]{12});
            Files.createDirectories(tmp);
            Files.createFile(tmp.resolve(".ready"));
            File backup=InstallFiles.activate(tmp.toFile(),cur.toFile(),repair.toFile());
            try(InputStream listing=Files.newInputStream(Paths.get("out/current.tsv"))){
                InstallFiles.retire(backup,listing,()->false);
            }
            verify(Files.readAllBytes(repair.resolve("user"))[0]==12,"repair preserves custom");
            System.out.println("PASS: atomic activation, cancel/resume, 0.5.42 S48 and binary retired, custom and edited files retained, repair preserves data");
        }finally{InstallFiles.clearStaging(root.toFile());}
    }
}
