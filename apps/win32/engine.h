#pragma once
#include <thread>
#include <mutex>

namespace usage {
constexpr UINT engineEvent=WM_APP+1;
struct Update { std::shared_ptr<Snapshot> snapshot; Text error; };
class Engine {
    winrt::handle process, input, job;
    std::thread reader;
    std::mutex gate;
    Update pending;
    HWND owner{};

    void post(Update frame) {
        std::lock_guard guard(gate);
        pending=std::move(frame);
        PostMessageW(owner,engineEvent,0,0);
    }
    void receive(HANDLE pipe) noexcept {
        try {
            winrt::init_apartment();
            std::string frame;
            char chunk[32768];
            DWORD count;
            while (ReadFile(pipe,chunk,sizeof(chunk),&count,nullptr) && count) {
                std::string_view tail(chunk,count);
                while (!tail.empty()) {
                    auto end=tail.find('\n');
                    frame.append(tail.substr(0,end));
                    if (frame.size()>64*1024*1024) throw std::length_error("engine line");
                    if(end==tail.npos) break;
                    tail.remove_prefix(end+1);
                    if (!frame.empty() && frame.back()=='\r') frame.pop_back();
                    if (frame.rfind("\xef\xbb\xbf",0)==0) frame.erase(0,3);
                    if (!frame.empty()) {
                        try { post({json::parse(frame),{}}); }
                        catch (...) { post({nullptr,L"用量数据格式不兼容，请检查引擎版本"}); }
                    }
                    frame.clear();
                }
            }
            winrt::uninit_apartment();
            post({nullptr,L"统计引擎已停止，点击刷新重试"});
        } catch (...) {
            post({nullptr,L"无法读取用量，请点击刷新重试"});
        }
    }
public:
    ~Engine() { stop(); }
    Update take() {
        std::lock_guard guard(gate);
        return std::exchange(pending,{});
    }
    void stop() {
        input.close();
        if (process && WaitForSingleObject(process.get(),1500)==WAIT_TIMEOUT)
            TerminateProcess(process.get(),1);
        job.close();
        if (reader.joinable()) {
            CancelSynchronousIo(reader.native_handle());
            reader.join();
        }
        process.close();
        take();
    }
    void start(HWND window) {
        stop();
        owner=window;
        wchar_t image[32768];
        const DWORD n=GetModuleFileNameW(nullptr,image,ARRAYSIZE(image));
        if (!n || n>=ARRAYSIZE(image)) throw std::runtime_error("application path");
        Text base(image,n);
        base.resize(base.find_last_of(L'\\')+1);
        const Text engine=base+L"UsageEngine.exe";
        SECURITY_ATTRIBUTES sa{sizeof(sa),nullptr,TRUE};
        winrt::handle childIn, childOut, output;
        check_bool(CreatePipe(childIn.put(),input.put(),&sa,0));
        check_bool(CreatePipe(output.put(),childOut.put(),&sa,0));
        check_bool(SetHandleInformation(input.get(),HANDLE_FLAG_INHERIT,0));
        check_bool(SetHandleInformation(output.get(),HANDLE_FLAG_INHERIT,0));
        winrt::handle discard{CreateFileW(L"NUL",GENERIC_WRITE,FILE_SHARE_WRITE|FILE_SHARE_READ,
                                         &sa,OPEN_EXISTING,0,nullptr)};
        check_bool(discard.get()!=INVALID_HANDLE_VALUE);
        // Do not pass any other inheritable handles the host may have received.
        SIZE_T bytes=0;
        InitializeProcThreadAttributeList(nullptr,1,0,&bytes);
        std::vector<char> attributes(bytes);
        STARTUPINFOEXW config{};
        auto& si=config.StartupInfo;
        si.cb=sizeof(config); si.dwFlags=STARTF_USESTDHANDLES;
        si.hStdInput=childIn.get(); si.hStdOutput=childOut.get(); si.hStdError=discard.get();
        HANDLE handles[]={si.hStdInput,si.hStdOutput,si.hStdError};
        config.lpAttributeList=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributes.data());
        check_bool(InitializeProcThreadAttributeList(config.lpAttributeList,1,0,&bytes));
        std::unique_ptr<std::remove_pointer_t<LPPROC_THREAD_ATTRIBUTE_LIST>, decltype(&DeleteProcThreadAttributeList)>
            cleanup(config.lpAttributeList, DeleteProcThreadAttributeList);
        check_bool(UpdateProcThreadAttribute(config.lpAttributeList,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
            handles,sizeof(handles),nullptr,nullptr));
        PROCESS_INFORMATION pi{};
        job.attach(CreateJobObjectW(nullptr,nullptr));
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if(!job || !SetInformationJobObject(job.get(),JobObjectExtendedLimitInformation,&limits,sizeof(limits)))
            job.close();
        check_bool(CreateProcessW(engine.c_str(),nullptr,nullptr,nullptr,TRUE,
            CREATE_NO_WINDOW|CREATE_SUSPENDED|EXTENDED_STARTUPINFO_PRESENT,nullptr,base.c_str(),&si,&pi));
        process.attach(pi.hProcess);
        winrt::handle thread{pi.hThread};
        if (job && !AssignProcessToJobObject(job.get(),process.get())) job.close();
        if (ResumeThread(thread.get())==DWORD(-1)) {
            TerminateProcess(process.get(),1);
            winrt::throw_last_error();
        }
        reader=std::thread([this,stream=std::move(output)] { receive(stream.get()); });
    }
    void refresh(HWND window) {
        DWORD n{};
        constexpr char cmd[]="refresh\n";
        if (!process || !input || WaitForSingleObject(process.get(),0)!=WAIT_TIMEOUT ||
            !WriteFile(input.get(),cmd,sizeof(cmd)-1,&n,nullptr)) start(window);
    }
};
}
