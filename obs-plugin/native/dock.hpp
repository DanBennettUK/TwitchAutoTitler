#pragma once
#include "engine.hpp"
#include <QWidget>
#include <QJsonArray>
#include <functional>

class QLabel;
class QCheckBox;
class QTableWidget;
class QLineEdit;
class QPlainTextEdit;
class QSpinBox;
class QTimer;
class QPushButton;

class TitlerDock final : public QWidget {
public:
    TitlerDock(Engine &engine, std::function<QJsonObject()> observe, QWidget *parent = nullptr);
    void refresh();
    void suspend();
private:
    Engine &engine;
    std::function<QJsonObject()> observation;
    QJsonObject state, renderedRules;
    QLabel *status, *error, *account, *category, *proposed, *scene, *countdown, *pinLabel, *lastUpdate, *authCode;
    QCheckBox *enabled;
    QTableWidget *games, *scenes;
    QPlainTextEdit *history;
    QSpinBox *stability, *cooldown;
    QTimer *timer;
    QPushButton *pause, *resumeBtn, *clearPinBtn, *editGameBtn, *removeGameBtn, *editSceneBtn, *removeSceneBtn;
    QPushButton *signInBtn, *cancelSignInBtn, *signOutBtn, *openSignIn;
    QString renderedHistory;
    QJsonObject pickCategory();
    void editGame(int index = -1);
    void editScene(int index = -1);
    void saveRules(QJsonObject rules);
    void send(QJsonObject value);
    void renderRules(const QJsonObject &rules);
};
