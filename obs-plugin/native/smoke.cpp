#include "dock.hpp"
#include <QApplication>
#include <QDir>
#include <QTimer>
#include <QJsonArray>
#include <QFile>
#include <QJsonDocument>
#include <cstdio>

int main(int argc, char **argv)
{
    std::fprintf(stderr, "smoke: creating Qt application\n");
    QApplication app(argc, argv);
    std::fprintf(stderr, "smoke: loading native engine\n");
    if (argc < 3) return 2;
    Engine engine;
    if (!engine.load(QString::fromLocal8Bit(argv[1]), QString::fromLocal8Bit(argv[2]))) return 3;
    std::fprintf(stderr, "smoke: creating dock\n");
    TitlerDock dock(engine, [] { return QJsonObject{{"Streaming", false}, {"StudioMode", false},
        {"ProgramScene", "Local smoke test"}, {"Sources", QJsonArray{}}}; });
    dock.setAttribute(Qt::WA_DontShowOnScreen);
    dock.resize(620, 600); dock.show();
    QTimer::singleShot(700, &app, [&] {
        auto rules = engine.snapshot()["Rules"].toObject();
        rules["Mappings"] = QJsonArray{QJsonObject{
            {"ExecutableIdentity", QDir::toNativeSeparators(QCoreApplication::applicationFilePath())},
            {"DisplayName", "Native smoke fixture"}, {"CategoryId", "42"}, {"CategoryName", "Native smoke fixture"},
            {"Priority", 0}, {"Enabled", true}}};
        engine.command({{"Action", "rules"}, {"Rules", rules}});
    });
    QTimer::singleShot(4000, &app, [&] {
        std::fprintf(stderr, "smoke: checking snapshot\n");
        const auto state = engine.snapshot();
        QFile output(QDir(QString::fromLocal8Bit(argv[2])).filePath("smoke.json"));
        if (output.open(QIODevice::WriteOnly)) output.write(QJsonDocument(state).toJson());
        dock.grab().save(QDir(QString::fromLocal8Bit(argv[2])).filePath("dock.png"));
        const bool success = !state.isEmpty() && !state["Rules"].toObject()["AutomationEnabled"].toBool()
            && !state["Connected"].toBool() && state["ProgramScene"].toString() == "Local smoke test"
            && state["ProposedCategory"].toString() == "Native smoke fixture"
            && state["Rules"].toObject()["Mappings"].toArray().size() == 1
            && state["Error"].toString().isEmpty();
        std::fprintf(stderr, "smoke: stopping engine\n");
        dock.suspend(); engine.stop(); app.exit(success ? 0 : 4);
        std::fprintf(stderr, "smoke: completed\n");
    });
    return app.exec();
}
