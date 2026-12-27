package io.github.ydxfkbg1630.spirepilot;

import android.app.*;
import android.os.*;
import android.content.*;
import java.io.*;
import java.util.*;
import java.util.zip.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import org.json.JSONObject;

public final class Engine extends Service {
    static volatile boolean active,ready,stopping;
    static volatile int percent=-1;
    static volatile String title="等待启动", detail="首次启动会离线解压运行库和模型，请预留 1.3 GB 空间。", diagnostic="";
    private static final int ID=47800;
    private static final String CHANNEL="pilot";
    private volatile java.lang.Process child;
    private volatile boolean cancel;
    private NotificationManager notifications;
    public IBinder onBind(Intent intent){return null;}
    private Notification notice(){
        PendingIntent home=PendingIntent.getActivity(this,0,new Intent(this,Home.class),PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stop=PendingIntent.getService(this,1,new Intent(this,Engine.class).setAction("stop"),PendingIntent.FLAG_IMMUTABLE);
        return new Notification.Builder(this,CHANNEL).setContentTitle("尖塔全程领航 · "+title)
            .setContentText(detail).setSmallIcon(R.drawable.pilot).setOngoing(true).setOnlyAlertOnce(true)
            .setContentIntent(home).addAction(android.R.drawable.ic_media_pause,"停止推理",stop).build();
    }
    public void onCreate(){
        super.onCreate();
        notifications=getSystemService(NotificationManager.class);
        notifications.createNotificationChannel(new NotificationChannel(CHANNEL,"本地推理",NotificationManager.IMPORTANCE_LOW));
    }
    private void status(String name,String msg){
        title=name;detail=msg;
        if(active&&!cancel) notifications.notify(ID,notice());
    }
    @Override public int onStartCommand(Intent i,int flags,int id){
        if(i!=null&&"stop".equals(i.getAction())){
            if(active){stopping=true;stopEngine();}else stopSelf();
        }else if(!active){
            cancel=false;stopping=false;active=true;ready=false;diagnostic="";
            title="正在准备";detail="正在读取本机资源";startForeground(ID,notice());
            new Thread(this::runEngine,"SpirePilot-worker").start();
        }
        return START_NOT_STICKY;
    }
    private void stopEngine(){
        cancel=true;
        java.lang.Process p=child;
        if(p!=null)p.destroy();
    }
    public void onDestroy(){stopEngine();super.onDestroy();}
    private void check() throws IOException{if(cancel)throw new InterruptedIOException();}
    private void retire(File dir, String inventory){
        if(dir==null||!dir.exists())return;
        try(InputStream entries=getAssets().open(inventory)){
            InstallFiles.retire(dir,entries,()->cancel);
        }catch(IOException e){
            android.util.Log.w("SpirePilot","稍后重试清理旧版内置资源",e);
        }
    }
    private File prepare() throws Exception{
        if(!Arrays.asList(Build.SUPPORTED_ABIS).contains("arm64-v8a"))throw new IOException("请在支持 ARM64 的安卓手机上运行");
        File dir=new File(getFilesDir(),"pilot-"+Payload.HASH);
        File old=new File(getFilesDir(),"pilot-"+Payload.PREVIOUS);
        File repair=new File(getFilesDir(),"pilot-repair-"+Payload.HASH);
        File runner=new File(dir,"runtime/bin/python3");
        if(new File(dir,".ready").exists()&&runner.canExecute()&&new File(dir,"server/advisor_server.py").isFile()){
            boolean complete=true;
            for(int i=0;i<Payload.MODELS.length;i++){
                File weight=new File(dir,"models/"+Payload.MODELS[i]);
                complete&=weight.isFile()&&weight.length()==Payload.SIZES[i];
            }
            if(complete){
                if(new File(old,".ready").exists())retire(old,"previous.tsv");
                retire(repair,"current.tsv");
                return dir;
            }
        }
        File tmp=new File(getFilesDir(),"pilot-preparing");
        InstallFiles.clearStaging(tmp);
        if(getFilesDir().getUsableSpace()<Payload.BYTES+134217728L)throw new IOException("请预留至少 1.3 GB 可用空间后重试");
        if(!tmp.mkdirs())throw new IOException("请检查应用存储空间");
        status(old.isDirectory()?"正在更新":"首次准备","正在解压运行库和六份权重，请保持应用开启");
        long bytes=0;int count=0;
        String prefix=tmp.getCanonicalPath()+"/";
        try(ZipInputStream z=new ZipInputStream(new BufferedInputStream(getAssets().open("payload.zip",android.content.res.AssetManager.ACCESS_STREAMING),262144))){
            byte[] buf=new byte[131072];ZipEntry e;
            while((e=z.getNextEntry())!=null){
                check();
                File f=new File(tmp,e.getName());
                if(!f.getCanonicalPath().startsWith(prefix)||e.isDirectory()||f.exists())throw new IOException("资源目录异常");
                File parent=f.getParentFile();
                if(!parent.isDirectory()&&!parent.mkdirs())throw new IOException("写入目录失败");
                try(FileOutputStream out=new FileOutputStream(f)){
                    int n;
                    while((n=z.read(buf))!=-1){
                        check();out.write(buf,0,n);bytes+=n;
                        if(bytes>Payload.BYTES)throw new IOException("资源长度异常");
                        percent=(int)(100*bytes/Payload.BYTES);
                    }
                }
                z.closeEntry();
                if(e.getName().startsWith("runtime/bin/")&&!f.setExecutable(true,true))throw new IOException("设置运行权限失败");
                count++;
            }
        }
        if(bytes!=Payload.BYTES||count!=Payload.FILES)throw new IOException("请重新安装完整推理助手");
        check();
        if(!new File(tmp,".ready").createNewFile())throw new IOException("请检查手机存储空间");
        File backup=InstallFiles.activate(tmp,dir,repair);
        if(old.isDirectory()||backup!=null){
            status("整理资源","正在清理旧版内置文件");
            retire(old,"previous.tsv");
            retire(backup,"current.tsv");
        }
        return dir;
    }
    static void handshake() throws Exception{
        try(Socket s=new Socket()){
            s.connect(new InetSocketAddress("127.0.0.1",ID),4000);s.setSoTimeout(10000);
            DataOutputStream out=new DataOutputStream(s.getOutputStream());
            byte[] json="{\"op\":\"hello\",\"id\":1}".getBytes(StandardCharsets.UTF_8);
            out.writeInt(Integer.reverseBytes(json.length+4));out.writeInt(Integer.reverseBytes(json.length));out.write(json);out.flush();
            DataInputStream in=new DataInputStream(s.getInputStream());int n=Integer.reverseBytes(in.readInt());
            if(n<=0||n>4194304)throw new IOException("服务握手长度异常");
            byte[] data=new byte[n];in.readFully(data);
            JSONObject reply=new JSONObject(new String(data,StandardCharsets.UTF_8));
            if(!reply.optBoolean("ok")||!reply.optString("server").startsWith("advisor/"))throw new IOException("请检查本机推理服务版本");
            for(String field:new String[]{"available_character_models","available_dread_character_models"}){
                JSONObject mapping=reply.optJSONObject(field);
                for(String model:Payload.MODELS){
                    String role=model.substring(0,model.indexOf('-'));
                    if(mapping==null||!model.equals(mapping.optString(role)))
                        throw new IOException("请重新安装完整版助手以恢复六角色权重");
                }
            }
        }
    }
    private void runEngine(){
        String last="";
        try{
            File base=prepare();check();percent=-1;
            status("正在加载模型","首次加载需要一点时间");
            String r=base.getAbsolutePath(),lib=r+"/runtime/lib",py=lib+"/python3.14";
            ProcessBuilder pb=new ProcessBuilder(r+"/runtime/bin/python3",r+"/server/advisor_server.py",
                "--models-dir",r+"/models","--vocab-dir",r+"/vocab","--host","127.0.0.1","--port","47800",
                "--device","cpu","--parent-pid",String.valueOf(android.os.Process.myPid())).directory(base).redirectErrorStream(true);
            Map<String,String> env=pb.environment();
            env.put("LD_LIBRARY_PATH",lib);env.put("PYTHONHOME",r+"/runtime");env.put("PYTHONPATH",py+":"+py+"/site-packages:"+r+"/server");
            env.put("HOME",getFilesDir().getAbsolutePath());env.put("TMPDIR",getCacheDir().getAbsolutePath());
            env.put("PYTHONUNBUFFERED","1");env.put("PYTHONDONTWRITEBYTECODE","1");
            env.put("OMP_NUM_THREADS",Integer.toString(Math.max(2,Math.min(4,Runtime.getRuntime().availableProcessors()/2))));
            child=pb.start();check();
            try(BufferedReader rd=new BufferedReader(new InputStreamReader(child.getInputStream(),StandardCharsets.UTF_8))){
                for(String line;(line=rd.readLine())!=null;){
                    check();
                    if(!line.trim().isEmpty())last=line;
                    if(!ready&&line.contains("READY listening on")){
                        handshake();check();ready=true;
                        status("推理已就绪","现在可以进入游戏。请保持助手在后台运行。");
                    }
                }
            }
            throw new IOException("推理进程已退出，退出码 "+child.waitFor());
        }catch(Exception ex){
            if(!cancel){
                String msg=ex.getMessage()==null?ex.getClass().getSimpleName():ex.getMessage();
                diagnostic=(last.length()>420?last.substring(last.length()-420):last);
                title="启动或运行中断";detail=msg.contains("error=13")?"系统限制了运行权限，请检查应用权限。":msg;
                if(last.contains("47800")&&last.contains("bind"))detail="请先关闭其他 SpireAdvisor 服务，再点启动推理。";
            }
        }finally{
            java.lang.Process p=child;
            if(p!=null&&p.isAlive()){
                p.destroy();
                try{if(!p.waitFor(2,java.util.concurrent.TimeUnit.SECONDS))p.destroyForcibly();}catch(InterruptedException e){p.destroyForcibly();}
            }
            child=null;
            new Handler(getMainLooper()).post(()->{
                if(cancel){title="推理已停止";detail="下次使用 SpireAdvisor 前，点「启动推理」。";diagnostic="";}
                active=false;ready=false;stopping=false;percent=-1;
                stopForeground(true);stopSelf();
            });
        }
    }
}
