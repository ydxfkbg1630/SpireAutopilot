package io.github.ydxfkbg1630.spirepilot;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.*;
import android.os.*;
import android.view.*;
import android.widget.*;
import java.util.*;

public final class Home extends Activity {
    private static final int NAVY=0xff0c1926, INK=0xff13293b, WHITE=0xfff2f6fa, MUTED=0xffb1c7d2, GOLD=0xffffcf88, MINT=0xff81e0ca;
    private final Handler handler=new Handler(Looper.getMainLooper());
    private final Runnable follow=new Runnable(){public void run(){refresh(); handler.postDelayed(this,500);}};
    private TextView state, desc, action, launch, log;
    private ProgressBar progress;
    private LinearLayout root;
    private int dp(int d){return Math.round(d*getResources().getDisplayMetrics().density);}
    private GradientDrawable rounded(int color,int radius){
        GradientDrawable d=new GradientDrawable();d.setColor(color);d.setCornerRadius(dp(radius));return d;
    }
    private void append(LinearLayout parent, View v, int gap){
        LinearLayout.LayoutParams p=new LinearLayout.LayoutParams(-1,-2);p.topMargin=dp(gap);parent.addView(v,p);
    }
    private TextView text(LinearLayout parent,String s,int size,int color,int top,boolean bold){
        TextView t=new TextView(this);t.setText(s);t.setTextSize(size);t.setTextColor(color);
        t.setLineSpacing(dp(3),1);if(bold)t.setTypeface(Typeface.DEFAULT_BOLD);
        append(parent,t,top);return t;
    }
    private TextView button(String s,int color,int fg,View.OnClickListener on){
        TextView b=text(root,s,17,fg,12,true);b.setGravity(Gravity.CENTER);b.setMinHeight(dp(54));b.setBackground(rounded(color,15));
        b.setClickable(true);b.setFocusable(true);b.setOnClickListener(on);return b;
    }
    @Override protected void onCreate(Bundle saved){
        super.onCreate(saved);
        getWindow().setStatusBarColor(NAVY);getWindow().setNavigationBarColor(NAVY);
        ScrollView view=new ScrollView(this);view.setBackgroundColor(NAVY);view.setFillViewport(true);
        root=new LinearLayout(this);root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(dp(24),dp(30),dp(24),dp(28));view.addView(root);setContentView(view);
        text(root,"尖塔全程领航    /    0.5.54",14,MINT,0,true);
        text(root,"领航推理助手",30,WHITE,8,true);
        text(root,"SpireAdvisor  ·  手机本地运行",15,MUTED,4,false);
        LinearLayout panel=new LinearLayout(this);panel.setOrientation(LinearLayout.VERTICAL);panel.setPadding(dp(20),dp(18),dp(20),dp(20));
        panel.setBackground(rounded(INK,20));append(root,panel,24);
        state=text(panel,"准备就绪",22,WHITE,0,true);
        desc=text(panel,"",15,MUTED,7,false);
        progress=new ProgressBar(this,null,android.R.attr.progressBarStyleHorizontal);progress.setMax(100);progress.setProgressTintList(android.content.res.ColorStateList.valueOf(MINT));append(panel,progress,12);
        action=button("启动推理",MINT,NAVY,v->{
            Intent i=new Intent(this,Engine.class);
            if(Engine.active){i.setAction("stop");startService(i);}
            else {startForegroundService(i);action.setEnabled(false);}
        });
        launch=button("打开游戏启动器",INK,WHITE,v->launchGame());
        text(root,"首次使用",18,GOLD,26,true);
        text(root,"1    在启动器中导入安卓完整版模组 ZIP。\n2    点「启动推理」，等到显示「推理已就绪」。\n3    进入游戏，点大肥鱼 → 设置，选择要交给 SpireAdvisor 的部分并保存。",15,WHITE,9,false);
        text(root,"局外选牌   在「策略 → 局外决策」选择「SpireAdvisor 优先」或「仅 SpireAdvisor」。\n战斗出牌   在「直播 → 战斗方式」选择 SpireAdvisor。\n仅用本地时，特殊选择由本地规则补齐。使用 API 辅助时，在「模型」页配置接口。",14,MUTED,17,false);
        log=text(root,"",13,MUTED,17,false);log.setTextIsSelectable(true);
        refresh();
    }
    private void launchGame(){
        ArrayList<Intent> apps=new ArrayList<>();ArrayList<String> labels=new ArrayList<>();
        for(String id:new String[]{"io.stamethyst","com.megacrit.sts2re","com.game.sts2launcher.modmanager","com.droiddeck.launcher"}){
            Intent i=getPackageManager().getLaunchIntentForPackage(id);
            if(i==null)continue;
            android.content.pm.ActivityInfo info=i.resolveActivityInfo(getPackageManager(),0);
            if(info!=null){apps.add(i);labels.add(info.loadLabel(getPackageManager()).toString());}
        }
        if(apps.size()==0) Toast.makeText(this,"请从桌面打开你的尖塔 2 启动器",Toast.LENGTH_LONG).show();
        else if(apps.size()==1) startActivity(apps.get(0));
        else new AlertDialog.Builder(this).setTitle("选择启动器").setItems(labels.toArray(new String[0]),(d,n)->startActivity(apps.get(n))).show();
    }
    private void refresh(){
        state.setText(Engine.title);desc.setText(Engine.detail);
        int pct=Engine.percent;progress.setVisibility(pct<0?View.GONE:View.VISIBLE);progress.setProgress(pct);
        action.setText(Engine.stopping?"正在停止…":Engine.active?"停止推理":"启动推理");
        action.setEnabled(!Engine.stopping);
        launch.setVisibility(Engine.ready?View.VISIBLE:View.GONE);
        log.setText(Engine.diagnostic);log.setVisibility(Engine.diagnostic.isEmpty()?View.GONE:View.VISIBLE);
    }
    @Override public void onResume(){super.onResume();handler.post(follow);}
    @Override public void onPause(){handler.removeCallbacks(follow);super.onPause();}
}
