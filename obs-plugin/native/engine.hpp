#pragma once
#include <QJsonObject>
#include <QString>
#include <windows.h>

class Engine {
public:
    bool load(const QString &library, const QString &directory, const QString &clientId = {});
    QJsonObject snapshot() const;
    bool command(const QJsonObject &value) const;
    void observe(const QJsonObject &value) const;
    void stop();
    ~Engine() { stop(); }
private:
    HMODULE module = nullptr;
    int (__cdecl *initialize)(const char *, const char *) = nullptr;
    int (__cdecl *send)(const char *) = nullptr;
    void (__cdecl *push)(const char *) = nullptr;
    char *(__cdecl *get)() = nullptr;
    void (__cdecl *release)(void *) = nullptr;
    void (__cdecl *shutdown)() = nullptr;
    bool running = false;
};
