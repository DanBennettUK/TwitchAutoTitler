#include "dock.hpp"
#include <obs-module.h>
#include <obs-frontend-api.h>
#include <QApplication>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QPointer>
#include <QSet>
#include <atomic>
#include <algorithm>
#include <memory>

OBS_DECLARE_MODULE()
OBS_MODULE_AUTHOR("Dan Bennett")
MODULE_EXPORT const char *obs_module_name(void) { return "TwitchAutoTitler"; }
MODULE_EXPORT const char *obs_module_description(void) { return "Automatic Twitch categories from local game and OBS scene rules."; }

namespace {
std::unique_ptr<Engine> engine;
QPointer<TitlerDock> dock;
std::atomic<bool> suspended{false};
bool callbackRegistered = false;
constexpr const char *dockId = "twitchautotitler-dock";

QString text(const char *value) { return QString::fromUtf8(value ? value : ""); }

struct Walk {
    QJsonArray &sources;
    QSet<obs_source_t *> &path;
    bool visible;
    int depth;
};

bool collect(obs_scene_t *, obs_sceneitem_t *item, void *opaque)
{
    auto &walk = *static_cast<Walk *>(opaque);
    auto *source = obs_sceneitem_get_source(item); // Borrowed for this callback.
    if (!source || walk.depth >= 32 || walk.path.contains(source)) return true;
    const bool visible = walk.visible && obs_sceneitem_visible(item) && obs_source_enabled(source);
    walk.path.insert(source);
    Walk nested{walk.sources, walk.path, visible, walk.depth + 1};
    if (obs_sceneitem_is_group(item)) {
        obs_scene_enum_items(obs_sceneitem_group_get_scene(item), collect, &nested);
    } else if (auto *scene = obs_scene_from_source(source)) {
        obs_scene_enum_items(scene, collect, &nested);
    } else {
        const auto id = text(obs_source_get_unversioned_id(source));
        bool explicitCapture = false;
        QString executable;
        if (id == "game_capture" || id == "window_capture") {
            auto *settings = obs_source_get_settings(source);
            const auto mode = text(obs_data_get_string(settings, "capture_mode"));
            const auto window = text(obs_data_get_string(settings, "window"));
            explicitCapture = id == "window_capture" || mode == "window";
            // win-capture encodes title:class:executable, escaping embedded colons as #3A.
            const auto parts = window.split(':');
            if (explicitCapture && parts.size() == 3) executable = parts[2];
            executable.replace("#3A", ":"); executable.replace("#22", "#");
            obs_data_release(settings);
        }
        walk.sources.append(QJsonObject{{"SourceIdentity", text(obs_source_get_uuid(source))},
            {"ExecutableIdentity", executable.isEmpty() ? QJsonValue::Null : QJsonValue(executable)},
            {"Enabled", obs_source_enabled(source)}, {"Visible", visible}, {"ParentVisible", walk.visible},
            {"ExplicitCapture", explicitCapture}, {"CaptureHintAmbiguous", executable.isEmpty()}});
    }
    walk.path.remove(source);
    return true;
}

QJsonObject observation()
{
    QJsonArray sources;
    QString programName, previewName;
    auto *program = obs_frontend_get_current_scene();
    if (program) {
        programName = text(obs_source_get_name(program));
        QSet<obs_source_t *> path{program};
        Walk walk{sources, path, true, 0};
        if (auto *scene = obs_scene_from_source(program)) obs_scene_enum_items(scene, collect, &walk);
        obs_source_release(program);
    }
    const bool studio = obs_frontend_preview_program_mode_active();
    if (studio) {
        auto *preview = obs_frontend_get_current_preview_scene();
        if (preview) { previewName = text(obs_source_get_name(preview)); obs_source_release(preview); }
    }
    return {{"Streaming", obs_frontend_streaming_active()}, {"StudioMode", studio},
        {"ProgramScene", programName}, {"PreviewScene", previewName}, {"Sources", sources}, {"Suspended", suspended.load()}};
}

void stop()
{
    suspended = true;
    if (dock) dock->suspend();
    if (engine) engine->stop();
}

void event(enum obs_frontend_event event, void *)
{
    if (!engine) return;
    if (event == OBS_FRONTEND_EVENT_STREAMING_STOPPING || event == OBS_FRONTEND_EVENT_PROFILE_CHANGING ||
        event == OBS_FRONTEND_EVENT_SCENE_COLLECTION_CHANGING || event == OBS_FRONTEND_EVENT_EXIT) {
        suspended = true;
        engine->observe({{"Streaming", false}, {"Sources", QJsonArray{}}, {"Suspended", true}});
    }
    if (event == OBS_FRONTEND_EVENT_PROFILE_CHANGING || event == OBS_FRONTEND_EVENT_SCENE_COLLECTION_CHANGING)
        engine->command({{"Action", "enable"}, {"Value", false}});
    if (event == OBS_FRONTEND_EVENT_EXIT) { stop(); return; }
    if (event == OBS_FRONTEND_EVENT_STREAMING_STARTED || event == OBS_FRONTEND_EVENT_STREAMING_STOPPED ||
        event == OBS_FRONTEND_EVENT_PROFILE_CHANGED || event == OBS_FRONTEND_EVENT_SCENE_COLLECTION_CHANGED ||
        event == OBS_FRONTEND_EVENT_FINISHED_LOADING) suspended = false;
    if (dock) QMetaObject::invokeMethod(dock, [] { if (dock) dock->refresh(); }, Qt::QueuedConnection);
}
}

bool obs_module_load(void)
{
    return true;
}

void obs_module_post_load(void)
{
    try {
        engine = std::make_unique<Engine>();
        const auto binary = text(obs_get_module_binary_path(obs_current_module()));
        const auto library = QFileInfo(binary).absoluteDir().filePath("titler-engine.dll");
        char *configPath = obs_module_config_path("");
        const auto directory = text(configPath); bfree(configPath);
        const auto dataDirectory = text(obs_get_module_data_path(obs_current_module()));
        QFile registration(QDir(dataDirectory).filePath("client-id.txt"));
        QString clientId;
        if (registration.open(QIODevice::ReadOnly)) {
            const auto value = registration.read(129).trimmed();
            const auto valid = !value.isEmpty() && value.size() <= 128 && std::all_of(value.cbegin(), value.cend(), [](char c) {
                const auto code = static_cast<unsigned char>(c);
                return (code >= 'A' && code <= 'Z') || (code >= 'a' && code <= 'z') || (code >= '0' && code <= '9');
            });
            if (valid) clientId = QString::fromLatin1(value);
        }
        if (directory.isEmpty() || !engine->load(library, directory, clientId)) {
            blog(LOG_ERROR, "[TwitchAutoTitler] Engine initialization failed. Check both DLLs, settings access, and close other OBS/companion instances.");
            engine.reset(); return;
        }
        dock = new TitlerDock(*engine, observation);
        if (!obs_frontend_add_dock_by_id(dockId, "TwitchAutoTitler", dock)) {
            delete dock; engine->stop(); engine.reset(); return;
        }
        obs_frontend_add_event_callback(event, nullptr);
        callbackRegistered = true;
            blog(LOG_INFO, "[TwitchAutoTitler] Ready. Preview mode is on.");
    } catch (...) {
        blog(LOG_ERROR, "[TwitchAutoTitler] Plugin initialization failed.");
        stop();
    }
}

void obs_module_unload(void)
{
    if (callbackRegistered) { obs_frontend_remove_event_callback(event, nullptr); callbackRegistered = false; }
    stop();
    if (dock) obs_frontend_remove_dock(dockId);
    engine.reset();
}
