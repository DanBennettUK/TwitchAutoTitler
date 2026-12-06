#include "engine.hpp"
#include <QJsonDocument>
#include <QFileInfo>

bool Engine::load(const QString &library, const QString &directory, const QString &clientId)
{
    const auto absoluteLibrary = QFileInfo(library).absoluteFilePath();
    module = LoadLibraryExW(reinterpret_cast<LPCWSTR>(absoluteLibrary.utf16()), nullptr,
                           LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!module) return false;
    initialize = reinterpret_cast<decltype(initialize)>(GetProcAddress(module, "titler_initialize"));
    send = reinterpret_cast<decltype(send)>(GetProcAddress(module, "titler_command"));
    push = reinterpret_cast<decltype(push)>(GetProcAddress(module, "titler_observe"));
    get = reinterpret_cast<decltype(get)>(GetProcAddress(module, "titler_snapshot"));
    release = reinterpret_cast<decltype(release)>(GetProcAddress(module, "titler_free"));
    shutdown = reinterpret_cast<decltype(shutdown)>(GetProcAddress(module, "titler_shutdown"));
    if (!initialize || !send || !push || !get || !release || !shutdown) return false;
    // NativeAOT libraries cannot be unloaded. Pin it until process exit, but stop all workers.
    HMODULE pinned = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                           reinterpret_cast<LPCWSTR>(initialize), &pinned)) return false;
    const auto configBytes = directory.toUtf8();
    const auto clientIdBytes = clientId.toUtf8();
    running = initialize(configBytes.constData(), clientIdBytes.isEmpty() ? "" : clientIdBytes.constData()) == 1;
    return running;
}

QJsonObject Engine::snapshot() const
{
    if (!running) return {};
    char *data = get();
    if (!data) return {};
    auto result = QJsonDocument::fromJson(QByteArray(data)).object();
    release(data);
    return result;
}

bool Engine::command(const QJsonObject &value) const
{
    return running && send(QJsonDocument(value).toJson(QJsonDocument::Compact).constData()) == 1;
}

void Engine::observe(const QJsonObject &value) const
{
    if (running) push(QJsonDocument(value).toJson(QJsonDocument::Compact).constData());
}

void Engine::stop()
{
    if (running) { running = false; shutdown(); }
}
