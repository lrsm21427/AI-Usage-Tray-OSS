#pragma once
#include <unordered_map>

namespace usage {
inline Text decimal(double number, int places=1) {
    if (!std::isfinite(number) || number<0) return L"—";
    wchar_t buffer[64]{};
    swprintf_s(buffer,L"%.*f",places,number);
    return buffer;
}
inline Text count(double n) {
    Text text=decimal(n,0);
    for (int i=int(text.size())-3;i>0;i-=3) text.insert(i,L",");
    return text;
}
inline Text compact(double n) {
    if (n>=100000000) return decimal(n/100000000,2)+L" 亿";
    if (n>=10000) return decimal(n/10000,1)+L" 万";
    return count(n);
}
inline double ratio(double n,double d) { return d>0 && n>=0 ? n/d : -1; }
inline Text pct(double p) { return p<0 ? L"—" : decimal(100*p)+L"%"; }
inline Text seconds(double v) { return v<0 ? L"—" : decimal(v,2)+L" s"; }
inline Text dayTip(const Day& day) {
    return day.date + L"    " + (day.source.empty() ? L"暂无记录" : count(day.tokens)+L"  "+day.source);
}

enum class Page { Home, Detail, Providers };
enum class Action { None, Home, Detail, Providers, Refresh, Range, Period, Session, Tip, Thumb };
struct Hit {
    Rect area{};
    Action action=Action::None;
    int index=0;
};

struct View {
    std::shared_ptr<Snapshot> data;
    Page page=Page::Home;
    int range=30, period=1;
    Text selected, message;
    float scroll[3]{}, maxScroll=0, thumbTravel=0;
    float mx=-1,my=-1;
    bool busy=true;
    std::vector<Hit> hits;
    float& offset() { return scroll[static_cast<int>(page)]; }
    Hit hit(float x,float y) const {
        for (auto it=hits.rbegin();it!=hits.rend();++it)
            if (inside(it->area,x,y)) return *it;
        return {};
    }
    const Session* session() const {
        if (data) for (auto const& r:data->sessions) if (r.id==selected) return &r;
        return nullptr;
    }
    void go(Page next) {
        page=next;
        hits.clear();
    }
    void open(int i) {
        if (!data || i<0 || i>=int(data->sessions.size())) return;
        selected=data->sessions[i].id;
        go(Page::Detail);
        offset()=0;
    }
    void move(float delta) { offset()=std::clamp(offset()+delta,0.f,maxScroll); }
};

class Dashboard {
    Canvas& c;
    View& v;
    const Snapshot* s;
    static constexpr float top=62, margin=18, pad=15, gap=12;
    const float W,H,bodyWidth,foot;
    float y=0;
    bool body=false;
    Text tooltip;
    bool clickable(Rect r, Action action, int index=0, const Text& tip={}) {
        if (body) {
            r.top=std::max(r.top,top);
            r.bottom=std::min(r.bottom,foot);
            if (height(r)<=0) return false;
        }
        v.hits.push_back({r,action,index});
        const bool over=inside(r,v.mx,v.my);
        if(over) tooltip=tip;
        return over;
    }
    void tab(float x,float w,const wchar_t* text,Action action,bool active) {
        auto r=box(x,10,w,42);
        const bool over=clickable(r,action);
        if (active || over) c.fill(r,active ? 0x22383e : hover,7);
        c.text(r,text,active ? cyan : over ? white : muted,14,center,true);
    }
    void button(Rect r,const wchar_t* text,Action action,int value=0,bool active=false) {
        bool over=clickable(r,action,value);
        c.fill(r,active ? 0x2a494d : over ? 0x424e60 : 0x2c3440,6);
        c.text(r,text,active ? cyan : over ? white : muted,13,center,true);
    }
    void bar(Rect r,double amount,Color color) {
        c.fill(r,track,height(r)/2);
        if (amount>0) {
            r.right=r.left+std::max(1.f,width(r)*std::clamp(float(amount),0.f,1.f));
            c.fill(r,color,std::min(width(r),height(r))/2);
        }
    }
    void section(float x,float w,float h,const Text& title) {
        c.fill(box(x,y,w,h),panel,10);
        c.text(box(x+pad,y+7,w-2*pad,30),title,white,15,left,true);
    }
    void frame() {
        c.fill(box(0,0,W,top),0x1a1e26);
        c.fill(box(0,top-1,W,1),rule);
        c.text(box(56,0,143,top),L"AI Usage Tray",white,19,left,true,true);
        tab(211,92,L"用量总览",Action::Home,v.page==Page::Home);
        tab(310,82,L"多平台",Action::Providers,v.page==Page::Providers);
        float planX=407;
        if (v.session()) {
            tab(399,92,L"会话详情",Action::Detail,v.page==Page::Detail);
            planX=506;
        }
        if (s && W-planX>221) c.text(box(planX,0,W-planX-132,top),s->plan,muted,13,right);
        button(box(W-112,14,94,34),v.busy ? L"刷新中…" : L"立即刷新",Action::Refresh);
        c.fill(box(0,foot,W,H-foot),0x191d25);
        c.fill(box(0,foot,W,1),rule);
        c.fill(box(margin,foot+13,7,7),v.message.empty() ? v.busy ? blue : cyan : amber,4);
        Text status=!v.message.empty() ? v.message : (s ? s->status : L"正在读取本机用量…");
        if (status.empty()) status=L"本机用量已更新";
        c.text(box(margin+15,foot,W-220,H-foot),status,muted,12);
        if(s) c.text(box(W-209,foot,191,H-foot),L"更新于  "+s->updated,muted,12,right);
    }
    struct Metric { Text label, value; Color color; };
    void metrics(std::initializer_list<Metric> items) {
        auto n=float(items.size());
        const float w=(bodyWidth-gap*(n-1))/n;
        float x=margin;
        for(const auto& m:items) {
            c.fill(box(x,y,w,80),panel,10);
            c.fill(box(x+pad,y+15,4,13),m.color,2);
            c.text(box(x+pad+11,y+8,w-pad*2-10,26),m.label,muted,13);
            int size=int(std::clamp((w-2*pad)*1.68f/std::max(1.f,float(m.value.length())),16.f,25.f));
            c.text(box(x+pad,y+31,w-pad*2,41),m.value,m.color,size,left,true,true);
            x+=w+gap;
        }
        y+=80+gap;
    }
    void quota() {
        if(s->limits.empty()) return;
        const int cols=s->limits.size()>1 ? 2 : 1;
        const float w=(bodyWidth-gap*(cols-1))/cols;
        for(int i=0;i<int(s->limits.size());i++) {
            auto& l=s->limits[i];
            float x=margin+(w+gap)*(i%cols);
            c.fill(box(x,y,w,68),panel,10);
            c.text(box(x+pad,y+7,w-168,28),l.name+L" · 剩余 "+pct(l.remaining/100),white,14,left,true);
            if (!l.reset.empty()) c.text(box(x+w-155,y+7,140,28),l.reset+L" 重置",muted,12,right);
            bar(box(x+pad,y+42,w-pad*2,8),l.remaining/100,l.remaining<=20 ? amber : blue);
            if ((i+1)%cols==0 || i+1==int(s->limits.size())) y+=68+gap;
        }
    }
    void trends() {
        constexpr float h=211;
        float w=std::floor(bodyWidth*0.625f), x=margin;
        section(x,w,h,L"Token 趋势");
        int i=0;
        for(int n:{7,30,365}) {
            button(box(x+w-186+59.f*i++,y+10,53,26),
                n==7 ? L"7 天" : n==30 ? L"30 天" : L"近一年",Action::Range,n,v.range==n);
        }
        const int n=std::min(v.range,int(s->days.size()));
        int start=int(s->days.size())-n;
        double peak=0;
        for(int j=start;j<int(s->days.size());++j) peak=std::max(peak,s->days[j].tokens);
        const float pw=w-2*pad;
        const float l=x+pad;
        if (n==0 || peak==0) c.text(box(l,y+43,pw,140),L"所选时段暂无用量",muted,14,center);
        else if(v.range==365) {
            const float col=pw/53, row=16.7f;
            for(int j=0;j<n;++j) {
                auto& day=s->days[j+start];
                const int pos=371-n+j;
                float u=l+(pos/7)*col;
                auto a=box(u,y+57+(pos%7)*row,col,row);
                bool over=clickable(a,Action::Tip,0,dayTip(day));
                const auto t=day.tokens/peak;
                c.fill(box(u,a.top,col-1.6f,row-2),over ? white : t<=0 ? track :
                    t<.15 ? 0x32505b : t<.35 ? 0x3e7a7e : t<.7 ? 0x50a9a5 : cyan,2);
            }
        } else {
            const float step=pw/n;
            for(int k=0;k<4;++k) c.fill(box(l,y+58+k*39.f,pw,1),rule);
            for(int j=0;j<n;++j) {
                const auto& day=s->days[start+j];
                const float u=l+j*step;
                bool over=clickable(box(u,y+43,step,135),Action::Tip,0,dayTip(day));
                float size=std::clamp(float(day.tokens/peak),0.f,1.f)*106;
                float bw=step*(v.range==7?.66f:.76f);
                const Color col=over ? white : j==n-1 ? cyan : 0x60a4d5;
                c.fill(box(u+(step-bw)/2,y+175-size,bw,size),col,2);
                if (v.range==7 && !day.source.empty())
                    c.text(box(u,y+150-size,step,23),compact(day.tokens),muted,11,center);
            }
            if (v.range==30) c.text(box(l,y+34,pw,22),L"峰值  "+count(peak),muted,11);
        }
        if(n>0) {
            c.text(box(l,y+179,pw/2,24),s->days[start].date,muted,12);
            c.text(box(l+pw/2,y+179,pw/2,24),s->days.back().date,muted,12,right);
        }
        x+=w+gap;
        w=bodyWidth-w-gap;
        section(x,w,h,L"高消耗时段");
        c.text(box(x+w-86,y+8,71,28),L"近 7 天",muted,12,right);
        if (s->hours.empty()) c.text(box(x,y+45,w,139),L"暂无时段记录",muted,14,center);
        int j=0;
        for(auto const& hour:s->hours) {
            if(j==5) break;
            float line=y+41+32.f*j++;
            c.text(box(x+pad,line,91,27),hour.time,muted,12);
            c.text(box(x+111,line,w-207,27),hour.source,white,12);
            c.text(box(x+w-94,line,79,27),compact(hour.tokens),purple,13,right,true);
            clickable(box(x,line,w,28),Action::Tip,0,hour.source+L"    "+count(hour.tokens));
            if(j<5)c.fill(box(x+pad,line+29,w-2*pad,1),rule);
        }
        y+=h+gap;
    }

    struct Cell {
        Text value;
        float percent;
        Color color=white;
        DWRITE_TEXT_ALIGNMENT align=right;
    };
    void line(std::initializer_list<Cell> cells,float size=36,bool header=false) {
        if(y+size>=top && y<foot) {
            float x=margin+pad-4, w=bodyWidth-2*pad+8;
            if(header) c.fill(box(margin+6,y,bodyWidth-12,size),0x1c2028,4);
            for(auto& item:cells) {
                float dx=w*item.percent*.01f;
                c.text(box(x+4,y,dx-8,size),item.value,header ? muted : item.color,
                       header || W<850 ? 12 : 13,item.align,!header && item.color!=white);
                x+=dx;
            }
        }
        y+=size;
    }
    void sessions() {
        struct Group { std::vector<int> rows; };
        std::vector<Group> groups;
        std::unordered_map<Text,size_t> ids;
        for(int i=0;i<int(s->sessions.size());++i) {
            auto [it,added]=ids.emplace(s->sessions[i].key,groups.size());
            if (added) groups.emplace_back();
            groups[it->second].rows.push_back(i);
        }
        constexpr float row=34, groupHeight=28;
        float h=86+groups.size()*groupHeight+s->sessions.size()*row;
        section(margin,bodyWidth,std::max(143.f,h),L"本机今日会话");
        c.text(box(W/2,y+7,W/2-margin-pad,30),std::to_wstring(s->sessions.size())+
               L" 个会话   ·   选择对话查看详情",muted,12,right);
        if (groups.empty()) {
            c.text(box(margin,y+38,bodyWidth,86),L"今天还没有本机 Codex 会话",muted,14,center);
            y+=143;
            return;
        }
        y+=42;
        line({{L"对话",27,muted,left},{L"模型",18,muted,left},{L"今日 Token",15},
              {L"缓存命中率",12},{L"输出",12},{L"会话累计 USD",16}},33,true);
        for (auto const& g:groups) {
            auto& first=s->sessions[g.rows.front()];
            c.fill(box(margin+7,y,bodyWidth-14,groupHeight),0x252e38,4);
            c.text(box(margin+pad,y,bodyWidth-270,groupHeight),first.project.empty() ? L"未分类" : first.project,
                   cyan,13,left,true);
            c.text(box(W-margin-pad-245,y,245,groupHeight),L"项目累计   "+first.projectCost,cyan,13,right);
            y+=groupHeight;
            for(auto i:g.rows) {
                auto& r=s->sessions[i];
                if(y+row<top || y>foot) { y+=row; continue; }
                auto area=box(margin+7,y,bodyWidth-14,row);
                if(clickable(area,Action::Session,i))
                    c.fill(area,hover,5);
                line({{r.title.empty() ? L"未命名对话" : r.title,27,white,left},
                       {r.model,18,muted,left},{count(r.today.total),15},
                       {pct(ratio(r.today.cached,r.today.input)),12,green},{count(r.today.output),12},
                       {r.all.cost,16,amber}},row);
            }
        }
        y+=11;
    }
    void home() {
        metrics({{L"今日本机 Token",count(s->today.total),cyan},{L"今日预估 USD",s->today.cost,amber},
                 s->lifetime>=0 ? Metric{L"账号累计 Token",compact(s->lifetime),blue} :
                                  Metric{L"今日输入 Token",count(s->today.input),blue},
                 s->peak>=0 ? Metric{L"账号单日峰值",compact(s->peak),purple} :
                              Metric{L"今日输出 Token",count(s->today.output),purple}});
        quota();
        trends();
        sessions();
    }
    void detail(const Session& r) {
        button(box(margin,y+8,78,32),L"‹  返回",Action::Home);
        c.text(box(margin+92,y,bodyWidth-270,29),r.title.empty() ? L"未命名对话" : r.title,
               white,17,left,true);
        c.text(box(margin+92,y+27,bodyWidth-270,20),r.project+L"   ·   "+r.model,muted,12);
        c.text(box(W-margin-176,y,176,48),r.last,muted,13,right);
        y+=57;
        auto& a=r.all;
        metrics({{L"会话累计 Token",count(a.total),white},{L"会话预估 USD",a.cost,amber},
                 {L"输入 Token",count(a.input),blue},{L"输出 Token",count(a.output),purple}});
        float w=(bodyWidth-2*gap)/3;
        auto meter=[&](int index,const Text& title,Color color,double part,double total) {
            float x=margin+index*(w+gap);
            auto fraction=ratio(part,total);
            c.fill(box(x,y,w,90),panel,10);
            c.text(box(x+pad,y+8,w-101,25),title,white,13,left,true);
            c.text(box(x+w-88,y+7,73,26),pct(fraction),color,15,right,true,true);
            bar(box(x+pad,y+42,w-pad*2,7),fraction,color);
            c.text(box(x+pad,y+56,w-2*pad,24),count(part)+L" / "+count(total),muted,12);
        };
        meter(0,L"输入缓存占比",green,a.cached,a.input);
        meter(1,L"推理输出占比",purple,r.reasoning,a.output);
        meter(2,L"上下文占用",cyan,r.context,r.window);
        y+=90+gap;
        if (!r.models.empty()) {
            section(margin,bodyWidth,86+r.models.size()*34.f,L"按模型统计");
            y+=42;
            line({{L"模型",25,white,left},{L"总 Token",17},{L"输入",16},
                  {L"其中缓存",16},{L"输出",12},{L"预估 USD",14}},32,true);
            for(auto& m:r.models)
                line({{m.name,25,cyan,left},{count(m.usage.total),17},{count(m.usage.input),16},
                      {count(m.usage.cached),16,green},{count(m.usage.output),12,purple},{m.usage.cost,14}},34);
            y+=12+gap;
        }
        section(margin,bodyWidth,std::max(134.f,86+r.turns.size()*36.f),L"对话轮次");
        c.text(box(W-margin-190,y+7,175,29),std::to_wstring(r.turns.size())+L" 轮",muted,13,right);
        y+=42;
        if (r.turns.empty()) {
            c.text(box(margin,y,bodyWidth,70),L"尚无轮次记录",muted,14,center);
            y+=92;
            return;
        }
        line({{L"记录时间",19,white,left},{L"状态",10,white,left},{L"TPS",8},
              {L"总 Token",15},{L"输出",10},{L"执行时间",14},{L"首 Token",12},{L"预估 USD",12}},32,true);
        int num=0;
        for(auto const& t:r.turns) {
            if (y+36<top || y>foot) {y+=36; continue;}
            if(num++%2) c.fill(box(margin+7,y,bodyWidth-14,36),0x232833);
            line({{t.time,19,white,left},{t.state,10,t.state==L"已完成"?green:amber,left},
                   {decimal(t.tps),8,cyan},{count(t.total),15},{count(t.output),10},
                   {seconds(t.seconds),14},{seconds(t.first),12},{t.cost,12,amber}});
        }
        y+=12;
    }
    void providers() {
        c.text(box(margin,y,230,34),L"多平台用量与费用",white,17,left,true);
        const wchar_t* labels[]={L"今日",L"近 7 天",L"近 30 天",L"全部"};
        for(int i=0;i<4;i++)
            button(box(W-margin-308+i*79.f,y,71,31),labels[i],Action::Period,i,v.period==i);
        y+=44;
        auto& a=s->overall[v.period];
        metrics({{L"合计 Token",count(a.total),white},{L"费用 USD",a.cost,amber},
                 {L"输入缓存占比",pct(ratio(a.cached,a.input)),green},{L"输出",count(a.output),purple}});
        section(margin,bodyWidth,87+s->providers.size()*57.f,L"平台明细");
        c.text(box(W-margin-264,y+8,248,28),L"条形表示 Token 用量占比",muted,12,right);
        y+=44;
        line({{L"来源",25,white,left},{L"总 Token",18},{L"输入",16},{L"其中缓存",16},
              {L"输出",12},{L"费用 USD",13}},32,true);
        for(auto& p:s->providers) {
            auto& stats=p.periods[v.period];
            line({{p.name,25,cyan,left},{count(stats.total),18},{count(stats.input),16},
                  {count(stats.cached),16,green},{count(stats.output),12,purple},{stats.cost,13,amber}},32);
            c.text(box(margin+pad,y-6,bodyWidth*.38f,23),p.status,muted,11);
            bar(box(margin+bodyWidth*.43f,y+4,bodyWidth*.57f-pad,5),ratio(stats.total,a.total),blue);
            y+=25;
        }
        y+=11;
    }
public:
    Dashboard(Canvas& surface,View& view,float w,float h) : c(surface),v(view),s(view.data.get()),
        W(w),H(h),bodyWidth(W-2*margin),foot(H-32) {}
    void draw() {
        v.hits.clear();
        frame();
        body=true;
        c.clip(box(0,top,W,foot-top));
        y=top+14-v.offset();
        const auto current=v.session();
        if(!s) {
            c.text(box(margin,top,bodyWidth,foot-top),
                v.message.empty() ? L"正在汇总用量…" : v.message,muted,16,center);
        } else if(v.page==Page::Detail && current) detail(*current);
        else if (v.page==Page::Providers) providers();
        else home();
        c.unclip();
        v.maxScroll=std::max(0.f,y+v.offset()+16-foot);
        if (v.offset()>v.maxScroll) {
            v.offset()=v.maxScroll;
            c.fill(box(0,0,W,H),background);
            Dashboard(c,v,W,H).draw();
            return;
        }
        if(v.maxScroll>0) {
            float high=foot-top-12;
            float thumb=std::max(34.f,high*high/(high+v.maxScroll));
            v.thumbTravel=high-thumb;
            float pos=top+6+v.thumbTravel*v.offset()/v.maxScroll;
            bool over=clickable(box(W-14,pos,14,thumb),Action::Thumb);
            c.fill(box(W-9,pos,5,thumb),over ? muted : 0x515f74,3);
        }
        if (!tooltip.empty()) {
            float w=std::clamp(tooltip.size()*8.f+12,195.f,std::min(410.f,W-24));
            float x=std::clamp(v.mx+11,12.f,W-w-12);
            float t=v.my>foot-48 ? v.my-43 : v.my+18;
            c.fill(box(x,t,w,32),0x0b0e13,6);
            c.text(box(x+10,t,w-20,32),tooltip,white,12,center);
        }
    }
};
}
