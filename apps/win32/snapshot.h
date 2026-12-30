#pragma once
#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <memory>
#include <string>
#include <vector>

namespace usage {
using Text = std::wstring;
struct Stats {
    double total, input, cached, output;
    Text cost;
};
struct Limit { Text name, reset; double remaining; };
struct Day { Text date, source; double tokens; };
struct Hour { Text time, source; double tokens; };
struct Model { Text name; Stats usage; };
struct Turn {
    Text time, state, cost;
    double total, output, seconds, first, tps;
};
struct Session {
    Text id, title, project, key, model, last, projectCost;
    Stats today, all;
    double context, window, reasoning;
    std::vector<Turn> turns;
    std::vector<Model> models;
};
using Periods = std::array<Stats,4>;
struct Provider { Text name, status; Periods periods; };
struct Snapshot {
    Text updated, status, plan;
    double lifetime, peak;
    Stats today;
    Periods overall;
    std::vector<Limit> limits;
    std::vector<Day> days;
    std::vector<Hour> hours;
    std::vector<Session> sessions;
    std::vector<Provider> providers;
};

namespace json {
using namespace winrt::Windows::Data::Json;
using Object = JsonObject;
inline Text str(const Object& v, const wchar_t* key, const wchar_t* fallback = L"") {
    auto hs = v.GetNamedString(key, fallback);
    Text text(hs.c_str(), hs.size());
    for (auto& c : text) if (c < L' ') c = L' ';
    return text;
}
inline double number(const Object& v, const wchar_t* key) {
    const auto value=v.GetNamedValue(key,nullptr);
    return value && value.ValueType()==JsonValueType::Number ? value.GetNumber() : -1.;
}
inline Stats stats(const Object& obj, const wchar_t* key) {
    auto v = obj.GetNamedObject(key, nullptr);
    if (!v) return {-1, -1, -1, -1, L"—"};
    return {number(v,L"total"), number(v,L"input"), number(v,L"cached"),
            number(v,L"output"), str(v,L"cost",L"—")};
}
inline Periods periods(const Object& v) {
    return {stats(v,L"today"), stats(v,L"week"), stats(v,L"month"), stats(v,L"all")};
}
template<class Fn>
void items(const Object& v, const wchar_t* key, Fn fn) {
    if (auto ar = v.GetNamedArray(key, nullptr))
        for (uint32_t i=0, count=ar.Size(); i<count; ++i) fn(ar.GetObjectAt(i));
}

// Parse on the pipe reader thread. Only the typed values cross to the window.
inline std::shared_ptr<Snapshot> parse(std::string_view line) {
    auto root = JsonObject::Parse(winrt::to_hstring(line));
    if (number(root,L"schema") != 1) throw std::runtime_error("usage schema");
    auto s = std::make_shared<Snapshot>();
    s->updated = str(root,L"updated");
    s->status = str(root,L"status");
    s->plan = str(root,L"plan");
    s->today = stats(root,L"today");
    s->lifetime = number(root,L"lifetime");
    s->peak = number(root,L"peak");
    s->overall = periods(root.GetNamedObject(L"overall", root));
    items(root,L"limits",[&](auto const& v) {
        s->limits.push_back({str(v,L"name"), str(v,L"reset"), number(v,L"remaining")});
    });
    items(root,L"days",[&](auto const& v) {
        s->days.push_back({str(v,L"date"), str(v,L"source"), number(v,L"tokens")});
    });
    items(root,L"hours",[&](auto const& v) {
        s->hours.push_back({str(v,L"time"), str(v,L"source"), number(v,L"tokens")});
    });
    items(root,L"providers",[&](auto const& v) {
        s->providers.push_back({str(v,L"name"), str(v,L"status"), periods(v)});
    });
    items(root,L"sessions",[&](auto const& v) {
        Session r;
        r.id = str(v,L"id"); r.title = str(v,L"title"); r.project = str(v,L"project");
        r.key = str(v,L"projectKey",r.project.c_str()); r.model = str(v,L"model");
        r.last = str(v,L"last"); r.projectCost = str(v,L"projectCost",L"—");
        r.today = stats(v,L"today"); r.all = stats(v,L"all");
        r.context = number(v,L"context"); r.window = number(v,L"window");
        r.reasoning = number(v,L"reasoning");
        items(v,L"turns",[&](auto const& t) {
            r.turns.push_back({str(t,L"time"), str(t,L"state"), str(t,L"cost",L"—"),
                number(t,L"total"), number(t,L"output"), number(t,L"seconds"),
                number(t,L"first"), number(t,L"tps")});
        });
        items(v,L"models",[&](auto const& m) {
            r.models.push_back({str(m,L"name"), stats(m,L"usage")});
        });
        s->sessions.emplace_back(std::move(r));
    });
    return s;
}
} // json
} // usage
