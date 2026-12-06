#include <obs-module.h>
#include <obs-frontend-api.h>
#include <QApplication>
#include <QDir>
#include <QFile>
#include <QWidget>
#include <QTimer>
#include <QTabWidget>
#include <QJsonDocument>
#include <QJsonObject>

OBS_DECLARE_MODULE()
static void event(enum obs_frontend_event type, void *)
{
    if (type != OBS_FRONTEND_EVENT_FINISHED_LOADING) return;
    auto *main = static_cast<QWidget *>(obs_frontend_get_main_window());
    QTimer::singleShot(6000, main, [main] {
        const QString directory = qEnvironmentVariable("TITLER_TEST_OUTPUT");
        if (directory.isEmpty()) return;
        auto *dock = main->findChild<QWidget *>("TwitchAutoTitlerDock");
        QDir().mkpath(directory);
        if (dock) {
            auto *tabs = dock->findChild<QTabWidget *>();
            if (tabs) for (int i = 0; i < tabs->count(); ++i) {
                tabs->setCurrentIndex(i);
                dock->grab().save(QDir(directory).filePath(QString("obs-tab-%1.png").arg(i)));
            }
        }
        QFile report(QDir(directory).filePath("obs-smoke.json"));
        if (report.open(QIODevice::WriteOnly)) report.write(QJsonDocument(QJsonObject{
            {"dockFound", dock != nullptr}, {"obsVersion", QString::fromUtf8(obs_get_version_string())},
            {"streaming", obs_frontend_streaming_active()}}).toJson());
        blog(LOG_INFO, "[TwitchAutoTitler test] dock=%s; closing isolated OBS", dock ? "found" : "MISSING");
        main->close();
    });
}
bool obs_module_load(void)
{
    if (qEnvironmentVariable("TITLER_TEST_OUTPUT").isEmpty()) return false;
    obs_frontend_add_event_callback(event, nullptr);
    return true;
}
void obs_module_unload(void) { obs_frontend_remove_event_callback(event, nullptr); }
