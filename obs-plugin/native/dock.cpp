#include "dock.hpp"
#include <QCheckBox>
#include <QComboBox>
#include <QDateTime>
#include <QDesktopServices>
#include <QDialog>
#include <QDialogButtonBox>
#include <QDir>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QJsonDocument>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QSaveFile>
#include <QScrollArea>
#include <QSignalBlocker>
#include <QSpinBox>
#include <QTabWidget>
#include <QTableWidget>
#include <QTextCursor>
#include <QTimer>
#include <QUrl>
#include <QVBoxLayout>

namespace {
QLabel *label(const QString &text = {})
{
    auto *result = new QLabel(text);
    result->setWordWrap(true);
    result->setTextFormat(Qt::PlainText);
    result->setTextInteractionFlags(Qt::TextSelectableByMouse);
    return result;
}
QPushButton *button(QBoxLayout *layout, const QString &text, const std::function<void()> &action)
{
    auto *result = new QPushButton(text);
    layout->addWidget(result);
    QObject::connect(result, &QPushButton::clicked, result, action);
    return result;
}
QTableWidget *table(const QStringList &columns)
{
    auto *result = new QTableWidget(0, columns.size());
    result->setHorizontalHeaderLabels(columns);
    result->horizontalHeader()->setStretchLastSection(true);
    result->setSelectionBehavior(QAbstractItemView::SelectRows);
    result->setSelectionMode(QAbstractItemView::SingleSelection);
    result->setEditTriggers(QAbstractItemView::NoEditTriggers);
    result->verticalHeader()->hide();
    return result;
}
void row(QTableWidget *table, int index, const QStringList &values)
{
    for (int c = 0; c < values.size(); ++c) {
        auto *item = new QTableWidgetItem(values[c]);
        item->setToolTip(values[c]);
        table->setItem(index, c, item);
    }
}
QString duration(int totalSeconds)
{
    const int days = totalSeconds / 86400;
    const int rem = totalSeconds % 86400;
    const auto hms = QString("%1:%2:%3").arg(rem / 3600, 2, 10, QChar('0'))
        .arg(rem / 60 % 60, 2, 10, QChar('0')).arg(rem % 60, 2, 10, QChar('0'));
    return days > 0 ? QString("%1.%2").arg(days).arg(hms) : hms;
}
int seconds(const QString &value)
{
    const int dot = int(value.indexOf('.'));
    const int colon = int(value.indexOf(':'));
    const int days = (dot > 0 && (colon < 0 || dot < colon)) ? value.left(dot).toInt() : 0;
    const auto parts = (days > 0 ? value.mid(dot + 1) : value).split(':');
    return parts.size() == 3 ? days * 86400 + parts[0].toInt() * 3600 + parts[1].toInt() * 60 + int(parts[2].toDouble()) : 0;
}
QWidget *scrollPage(QWidget *page)
{
    auto *area = new QScrollArea;
    area->setWidget(page);
    area->setWidgetResizable(true);
    area->setFrameShape(QFrame::NoFrame);
    return area;
}
QString defaultGameName(const QString &executablePath)
{
    auto name = QFileInfo(executablePath.trimmed()).completeBaseName();
    for (const QString &suffix : {QStringLiteral("-Win64-Shipping"), QStringLiteral("-Win64-Test"),
                                  QStringLiteral("-Shipping"), QStringLiteral("-Win64")}) {
        if (name.endsWith(suffix, Qt::CaseInsensitive)) {
            name.chop(suffix.size());
            break;
        }
    }
    name.replace('_', ' ');
    name.replace('-', ' ');
    return name.simplified();
}
QStringList mappingIdentities(const QJsonObject &mapping)
{
    QStringList identities;
    const auto primary = mapping["ExecutableIdentity"].toString().trimmed();
    if (!primary.isEmpty()) identities << primary;
    for (const auto value : mapping["AdditionalExecutableIdentities"].toArray()) {
        const auto alias = value.toString().trimmed();
        if (!alias.isEmpty() && !identities.contains(alias, Qt::CaseInsensitive)) identities << alias;
    }
    return identities;
}
}

TitlerDock::TitlerDock(Engine &engine, std::function<QJsonObject()> observe, QWidget *parent)
    : QWidget(parent), engine(engine), observation(std::move(observe))
{
    setMinimumSize(360, 320);
    setObjectName("TwitchAutoTitlerDock");
    auto *layout = new QVBoxLayout(this);
    layout->setContentsMargins(10, 10, 10, 10);
    enabled = new QCheckBox("Enable automatic category changes");
    enabled->setToolTip("Category changes happen only while OBS is streaming and Twitch shows your channel as live.");
    layout->addWidget(enabled);
    connect(enabled, &QCheckBox::clicked, this, [this](bool value) { send({{"Action", "enable"}, {"Value", value}}); });
    status = label("Starting local preview…");
    layout->addWidget(status);
    error = label();
    error->setStyleSheet("color: #f6b870;");
    layout->addWidget(error);
    auto *tabs = new QTabWidget;
    layout->addWidget(tabs);

    auto *statusPage = new QWidget;
    auto *statusLayout = new QVBoxLayout(statusPage);
    auto *facts = new QFormLayout;
    account = label(); category = label(); proposed = label(); scene = label(); countdown = label(); pinLabel = label();
    facts->addRow("Twitch account", account);
    facts->addRow("Current category", category);
    facts->addRow("Next category", proposed);
    facts->addRow("OBS scene", scene);
    facts->addRow("Next change in", countdown);
    facts->addRow("Pinned category", pinLabel);
    statusLayout->addLayout(facts);
    auto *controls = new QHBoxLayout;
    pause = button(controls, "Pause", [this] { send({{"Action", "pause"}, {"Value", true}}); });
    resumeBtn = button(controls, "Resume", [this] { send({{"Action", "resume"}}); });
    statusLayout->addLayout(controls);
    auto *pins = new QHBoxLayout;
    button(pins, "Pin a category…", [this] {
        auto choice = pickCategory();
        if (!choice.isEmpty()) send({{"Action", "pin"}, {"Id", choice["Id"]}, {"Name", choice["Name"]}});
    });
    clearPinBtn = button(pins, "Clear pin", [this] { send({{"Action", "unpin"}}); });
    statusLayout->addLayout(pins);
    lastUpdate = label(); statusLayout->addWidget(lastUpdate);
    statusLayout->addWidget(label("Steam games appear automatically when matched to a Twitch category, or add any game in Games. If you change your Twitch category yourself, select Resume before automation continues."));
    statusLayout->addStretch();
    tabs->addTab(scrollPage(statusPage), "Status");

    auto *gamesPage = new QWidget;
    auto *gamesLayout = new QVBoxLayout(gamesPage);
    gamesLayout->addWidget(label("Steam games appear automatically when opened, or select Add… for other launchers and custom category matches. Untick Use to ignore a game."));
    games = table({"Game", "Twitch category", "Use"});
    gamesLayout->addWidget(games);
    auto *gameButtons = new QHBoxLayout;
    button(gameButtons, "Add…", [this] { editGame(); });
    editGameBtn = button(gameButtons, "Edit…", [this] { if (games->currentRow() >= 0) editGame(games->currentRow()); });
    removeGameBtn = button(gameButtons, "Remove", [this] {
        const int selected = games->currentRow();
        if (selected < 0) return;
        auto rules = state["Rules"].toObject();
        auto entries = rules["Mappings"].toArray();
        if (selected >= entries.size()) return;
        const auto removedIdentities = mappingIdentities(entries[selected].toObject());
        entries.removeAt(selected);
        rules["Mappings"] = entries;
        QJsonArray blacklist;
        for (const auto value : rules["BlacklistedExecutableIdentities"].toArray())
            if (!removedIdentities.contains(value.toString(), Qt::CaseInsensitive)) blacklist.append(value);
        rules["BlacklistedExecutableIdentities"] = blacklist;
        saveRules(rules);
    });
    gamesLayout->addLayout(gameButtons);
    connect(games, &QTableWidget::cellDoubleClicked, this, [this](int selected, int column) {
        if (column != 2) editGame(selected);
    });
    connect(games, &QTableWidget::itemSelectionChanged, this, [this] {
        const bool hasRow = games->currentRow() >= 0 && games->currentRow() < games->rowCount();
        editGameBtn->setEnabled(hasRow);
        removeGameBtn->setEnabled(hasRow);
    });
    connect(games, &QTableWidget::itemChanged, this, [this](QTableWidgetItem *item) {
        if (item->column() != 2) return;
        auto rules = state["Rules"].toObject();
        auto entries = rules["Mappings"].toArray();
        const int selected = item->row();
        if (selected < 0 || selected >= entries.size()) return;
        auto mapping = entries[selected].toObject();
        const auto identities = mappingIdentities(mapping);
        const bool use = item->checkState() == Qt::Checked;
        mapping["Enabled"] = use;
        entries.replace(selected, mapping);
        rules["Mappings"] = entries;

        QJsonArray blacklist;
        for (const auto value : rules["BlacklistedExecutableIdentities"].toArray())
            if (!identities.contains(value.toString(), Qt::CaseInsensitive)) blacklist.append(value);
        if (!use) for (const auto &identity : identities) blacklist.append(identity);
        rules["BlacklistedExecutableIdentities"] = blacklist;
        saveRules(rules);
    });
    tabs->addTab(gamesPage, "Games");

    auto *scenesPage = new QWidget;
    auto *scenesLayout = new QVBoxLayout(scenesPage);
    scenesLayout->addWidget(label("Scene rules follow OBS's Program scene, not the Studio Mode Preview. A pause rule also overrides a pinned category."));
    scenes = table({"Scene", "Action", "Category", "Enabled"});
    scenesLayout->addWidget(scenes);
    auto *sceneButtons = new QHBoxLayout;
    button(sceneButtons, "Add…", [this] { editScene(); });
    editSceneBtn = button(sceneButtons, "Edit…", [this] { if (scenes->currentRow() >= 0) editScene(scenes->currentRow()); });
    removeSceneBtn = button(sceneButtons, "Remove", [this] {
        const int selected = scenes->currentRow(); if (selected < 0) return;
        auto rules = state["Rules"].toObject(); auto entries = rules["SceneRules"].toArray();
        if (selected >= entries.size()) return;
        entries.removeAt(selected); rules["SceneRules"] = entries; saveRules(rules);
    });
    scenesLayout->addLayout(sceneButtons);
    connect(scenes, &QTableWidget::cellDoubleClicked, this, [this](int selected, int) { editScene(selected); });
    connect(scenes, &QTableWidget::itemSelectionChanged, this, [this] {
        const bool hasRow = scenes->currentRow() >= 0 && scenes->currentRow() < scenes->rowCount();
        editSceneBtn->setEnabled(hasRow);
        removeSceneBtn->setEnabled(hasRow);
    });
    tabs->addTab(scenesPage, "Scenes");

    auto *settings = new QWidget;
    auto *settingsLayout = new QVBoxLayout(settings);
    settingsLayout->addWidget(label("Connect your Twitch account"));
    settingsLayout->addWidget(label("Sign in to let TwitchAutoTitler update your channel category."));
    auto *authButtons = new QHBoxLayout;
    signInBtn = button(authButtons, "Sign in with Twitch", [this] { send({{"Action", "sign_in"}}); });
    cancelSignInBtn = button(authButtons, "Cancel sign-in", [this] { send({{"Action", "cancel_sign_in"}}); });
    signOutBtn = button(authButtons, "Sign out", [this] { send({{"Action", "sign_out"}}); });
    settingsLayout->addLayout(authButtons);
    authCode = label(); settingsLayout->addWidget(authCode);
    openSignIn = button(settingsLayout, "Open Twitch sign-in", [this] {
        const QUrl url(state["VerificationUrl"].toString());
        if (url.scheme() == "https" && (url.host() == "www.twitch.tv" || url.host() == "twitch.tv" || url.host() == "id.twitch.tv"))
            QDesktopServices::openUrl(url);
    });
    auto *timing = new QFormLayout;
    stability = new QSpinBox; stability->setRange(0, 3600); stability->setSuffix(" seconds");
    cooldown = new QSpinBox; cooldown->setRange(0, 86400); cooldown->setSuffix(" seconds");
    timing->addRow("Wait before changing", stability); timing->addRow("Time between changes", cooldown);
    settingsLayout->addLayout(timing);
    button(settingsLayout, "Save timing", [this] {
        auto rules = state["Rules"].toObject();
        rules["StabilityDelay"] = duration(stability->value());
        rules["Cooldown"] = duration(cooldown->value());
        saveRules(rules);
    });
    auto *transfer = new QHBoxLayout;
    button(transfer, "Export rules…", [this] {
        const auto path = QFileDialog::getSaveFileName(this, "Export rules", "twitchautotitler-rules.json", "JSON (*.json)");
        if (path.isEmpty()) return;
        auto rules = state["Rules"].toObject(); rules["AutomationEnabled"] = false; rules["Pin"] = QJsonValue::Null;
        QSaveFile file(path);
        const auto bytes = QJsonDocument(rules).toJson();
        if (!file.open(QIODevice::WriteOnly) || file.write(bytes) != bytes.size() || !file.commit())
            QMessageBox::warning(this, "Export failed", "Couldn't save the rules file.");
    });
    button(transfer, "Import rules…", [this] {
        const auto path = QFileDialog::getOpenFileName(this, "Import rules", {}, "JSON (*.json)");
        if (path.isEmpty()) return;
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly) || file.size() > 1024 * 512) {
            QMessageBox::warning(this, "Import failed", "Choose a readable rules file under 512 KB."); return;
        }
        QJsonParseError parse;
        auto document = QJsonDocument::fromJson(file.readAll(), &parse);
        if (parse.error != QJsonParseError::NoError || !document.isObject()) {
            QMessageBox::warning(this, "Import failed", "This file doesn't contain valid rules."); return;
        }
        send({{"Action", "enable"}, {"Value", false}});
        saveRules(document.object());
    });
    settingsLayout->addLayout(transfer);
    settingsLayout->addWidget(label("Your rules are separate from the companion app. Exported files never include Twitch sign-in details. OBS always starts in preview mode."));
    settingsLayout->addStretch();
    tabs->addTab(scrollPage(settings), "Settings");

    history = new QPlainTextEdit; history->setReadOnly(true); history->setMaximumBlockCount(100);
    history->setAccessibleName("Category automation activity");
    tabs->addTab(history, "Activity");
    editGameBtn->setEnabled(false);
    removeGameBtn->setEnabled(false);
    editSceneBtn->setEnabled(false);
    removeSceneBtn->setEnabled(false);
    timer = new QTimer(this);
    connect(timer, &QTimer::timeout, this, &TitlerDock::refresh);
    timer->start(500);
    refresh();
}

void TitlerDock::send(QJsonObject value)
{
    if (!engine.command(value)) error->setText("Couldn't complete that action. Try again.");
}

void TitlerDock::saveRules(QJsonObject rules) { send({{"Action", "rules"}, {"Rules", rules}}); }

void TitlerDock::suspend()
{
    timer->stop();
    engine.observe({{"Streaming", false}, {"StudioMode", false}, {"Sources", QJsonArray{}}, {"Suspended", true}});
}

void TitlerDock::refresh()
{
    if (observation) engine.observe(observation());
    state = engine.snapshot();
    if (state.isEmpty()) { status->setText("Category automation isn't available right now."); return; }
    const auto rules = state["Rules"].toObject();
    const QSignalBlocker block(enabled);
    enabled->setChecked(rules["AutomationEnabled"].toBool());
    status->setText(state["Status"].toString());
    error->setText(state["Error"].toString()); error->setVisible(!error->text().isEmpty());
    account->setText(state["Account"].toString()); category->setText(state["CurrentCategory"].toString());
    proposed->setText(state["ProposedCategory"].toString());
    scene->setText(state["ProgramScene"].toString() + (state["Streaming"].toBool() ? " · streaming" : " · not streaming"));
    pinLabel->setText(rules["Pin"].isObject() ? rules["Pin"].toObject()["CategoryName"].toString() : "None");
    const bool paused = rules["Paused"].toBool();
    const bool manualHold = state["ManualHold"].toBool();
    pause->setEnabled(!paused);
    resumeBtn->setEnabled(paused || manualHold);
    clearPinBtn->setEnabled(rules["Pin"].isObject());
    const bool connected = state["Connected"].toBool();
    const bool signingIn = state["SigningIn"].toBool();
    signInBtn->setEnabled(state["TwitchConfigured"].toBool() && !connected && !signingIn);
    cancelSignInBtn->setEnabled(signingIn);
    signOutBtn->setEnabled(connected || signingIn);
    const auto ready = QDateTime::fromString(state["ReadyAtUtc"].toString(), Qt::ISODateWithMs);
    countdown->setText(ready.isValid() ? QString("%1 seconds").arg(qMax<qint64>(0, QDateTime::currentDateTimeUtc().secsTo(ready)))
                                    : manualHold ? "Paused after a manual change" : "None");
    lastUpdate->setText(state["LastUpdate"].toString());
    authCode->setText(state["UserCode"].toString().isEmpty() ? signingIn ? "Requesting sign-in…" : ""
                      : "Enter this code on Twitch: " + state["UserCode"].toString());
    openSignIn->setVisible(!state["VerificationUrl"].toString().isEmpty());
    if (rules != renderedRules) { renderRules(rules); renderedRules = rules; }
    editGameBtn->setEnabled(games->currentRow() >= 0 && games->currentRow() < games->rowCount());
    removeGameBtn->setEnabled(games->currentRow() >= 0 && games->currentRow() < games->rowCount());
    editSceneBtn->setEnabled(scenes->currentRow() >= 0 && scenes->currentRow() < scenes->rowCount());
    removeSceneBtn->setEnabled(scenes->currentRow() >= 0 && scenes->currentRow() < scenes->rowCount());
    QStringList lines; for (const auto value : state["History"].toArray()) lines << value.toString();
    const auto text = lines.join('\n');
    if (text != renderedHistory) { history->setPlainText(text); history->moveCursor(QTextCursor::End); renderedHistory = text; }
}

void TitlerDock::renderRules(const QJsonObject &rules)
{
    const QSignalBlocker gameChanges(games);
    auto entries = rules["Mappings"].toArray();
    const int selectedGame = games->currentRow();
    games->setRowCount(entries.size());
    QStringList excluded;
    for (const auto value : rules["BlacklistedExecutableIdentities"].toArray()) excluded << value.toString();
    for (int i = 0; i < entries.size(); ++i) {
        auto m = entries[i].toObject();
        const auto identity = m["ExecutableIdentity"].toString();
        row(games, i, {m["DisplayName"].toString(), m["CategoryName"].toString(), {}});
        if (auto *gameCell = games->item(i, 0)) gameCell->setToolTip(identity);
        auto *use = new QTableWidgetItem;
        use->setFlags(Qt::ItemIsEnabled | Qt::ItemIsSelectable | Qt::ItemIsUserCheckable);
        bool isExcluded = excluded.contains(identity, Qt::CaseInsensitive);
        for (const auto value : m["AdditionalExecutableIdentities"].toArray())
            isExcluded = isExcluded || excluded.contains(value.toString(), Qt::CaseInsensitive);
        use->setCheckState(m["Enabled"].toBool(true) && !isExcluded
            ? Qt::Checked : Qt::Unchecked);
        use->setToolTip(identity);
        games->setItem(i, 2, use);
    }
    if (selectedGame >= 0 && selectedGame < games->rowCount()) games->selectRow(selectedGame);
    entries = rules["SceneRules"].toArray();
    const int selectedScene = scenes->currentRow();
    scenes->setRowCount(entries.size());
    for (int i = 0; i < entries.size(); ++i) {
        auto m = entries[i].toObject();
        row(scenes, i, {m["SceneName"].toString(), m["Action"].toString() == "Suspend" ? "Pause automation" : "Use category",
            m["CategoryName"].toString(), m["Enabled"].toBool() ? "Yes" : "No"});
    }
    if (selectedScene >= 0 && selectedScene < scenes->rowCount()) scenes->selectRow(selectedScene);
    if (!stability->hasFocus()) stability->setValue(seconds(rules["StabilityDelay"].toString()));
    if (!cooldown->hasFocus()) cooldown->setValue(seconds(rules["Cooldown"].toString()));
}

QJsonObject TitlerDock::pickCategory()
{
    if (!state["Connected"].toBool()) {
        QMessageBox::information(this, "Connect Twitch", "Sign in from Settings to search categories."); return {};
    }
    QDialog dialog(this); dialog.setWindowTitle("Choose Twitch category"); dialog.resize(480, 430);
    auto *layout = new QVBoxLayout(&dialog);
    auto *query = new QLineEdit; query->setPlaceholderText("Search by game or category name"); layout->addWidget(query);
    auto *results = new QListWidget;
    auto *message = label("Search for a game, then choose the category you want.");
    QByteArray previous;
    bool searching = false;
    auto *search = button(layout, "Search", [&] {
        if (query->text().trimmed().isEmpty()) return;
        results->clear(); previous.clear(); searching = true;
        message->setText("Searching…");
        engine.command({{"Action", "search"}, {"Text", query->text().trimmed()}});
    });
    connect(query, &QLineEdit::returnPressed, search, &QPushButton::click);
    layout->addWidget(message); layout->addWidget(results);
    auto *buttons = new QDialogButtonBox(QDialogButtonBox::Ok | QDialogButtonBox::Cancel);
    buttons->button(QDialogButtonBox::Ok)->setEnabled(false); layout->addWidget(buttons);
    connect(results, &QListWidget::itemSelectionChanged, &dialog, [&] { buttons->button(QDialogButtonBox::Ok)->setEnabled(results->currentRow() >= 0); });
    connect(buttons, &QDialogButtonBox::accepted, &dialog, &QDialog::accept);
    connect(buttons, &QDialogButtonBox::rejected, &dialog, &QDialog::reject);
    QTimer poll;
    connect(&poll, &QTimer::timeout, &dialog, [&] {
        const auto snapshot = engine.snapshot();
        if (!snapshot["Error"].toString().isEmpty()) message->setText(snapshot["Error"].toString());
        const auto categories = snapshot["Categories"].toArray();
        const auto encoded = QJsonDocument(categories).toJson(QJsonDocument::Compact);
        if (!searching || snapshot["Busy"].toBool() || encoded == previous) return;
        previous = encoded; searching = false;
        results->clear();
        for (const auto value : categories) {
            auto entry = value.toObject();
            auto *item = new QListWidgetItem(entry["Name"].toString() + "  (" + entry["Id"].toString() + ")", results);
            item->setData(Qt::UserRole, entry);
        }
        message->setText(categories.isEmpty() ? "No results. Try another name." : "Choose a category from the list.");
    });
    poll.start(200);
    return dialog.exec() == QDialog::Accepted && results->currentItem()
        ? results->currentItem()->data(Qt::UserRole).toJsonObject() : QJsonObject{};
}

void TitlerDock::editGame(int index)
{
    const auto rulesSnapshot = state["Rules"].toObject();
    const auto entries = rulesSnapshot["Mappings"].toArray();
    const auto old = index >= 0 && index < entries.size() ? entries[index].toObject() : QJsonObject{};

    QStringList excluded;
    for (const auto value : rulesSnapshot["BlacklistedExecutableIdentities"].toArray()) excluded << value.toString();
    bool initiallyExcluded = false;
    for (const auto &identity : mappingIdentities(old))
        initiallyExcluded = initiallyExcluded || excluded.contains(identity, Qt::CaseInsensitive);

    QDialog dialog(this);
    dialog.setWindowTitle(old.isEmpty() ? "Add game" : "Edit game");
    dialog.resize(480, 320);
    auto *layout = new QVBoxLayout(&dialog);
    auto *form = new QFormLayout;

    auto *running = new QComboBox;
    running->addItem("Choose a running app (optional)…", QString{});
    for (const auto value : state["Processes"].toArray()) {
        const auto path = value.toString();
        if (!path.isEmpty())
            running->addItem(QFileInfo(path).fileName() + "  —  " + path, path);
    }
    if (old.isEmpty()) form->addRow("Running app", running);

    auto *exeRow = new QWidget;
    auto *exeLayout = new QHBoxLayout(exeRow);
    exeLayout->setContentsMargins(0, 0, 0, 0);
    auto *executable = new QLineEdit(old["ExecutableIdentity"].toString());
    executable->setPlaceholderText("Full path or executable name (e.g. GTA6.exe)");
    exeLayout->addWidget(executable, 1);

    auto *displayName = new QLineEdit(old["DisplayName"].toString());
    displayName->setPlaceholderText("Shown in the Games list");

    button(exeLayout, "Browse…", [&] {
        const auto selectedPath = QFileDialog::getOpenFileName(&dialog, "Choose game executable", {}, "Programs (*.exe)");
        if (selectedPath.isEmpty()) return;
        const auto nativePath = QDir::toNativeSeparators(selectedPath);
        executable->setText(nativePath);
        if (displayName->text().trimmed().isEmpty()) displayName->setText(defaultGameName(nativePath));
    });
    connect(running, &QComboBox::currentIndexChanged, &dialog, [&](int selectedIndex) {
        if (selectedIndex <= 0) return;
        const auto path = running->itemData(selectedIndex).toString();
        if (path.isEmpty()) return;
        executable->setText(path);
        if (displayName->text().trimmed().isEmpty()) displayName->setText(defaultGameName(path));
    });

    auto *priority = new QSpinBox;
    priority->setRange(-100, 100);
    priority->setValue(old["Priority"].toInt(0));
    priority->setToolTip("Higher priority wins when multiple mapped games are running.");

    auto *active = new QCheckBox("Use this game for automatic category changes");
    active->setChecked(old.isEmpty() || (old["Enabled"].toBool(true) && !initiallyExcluded));

    QJsonObject choice{{"Id", old["CategoryId"]}, {"Name", old["CategoryName"]}};
    auto *categoryName = label(choice["Name"].toString().isEmpty() ? "None selected" : choice["Name"].toString());

    form->addRow("Executable", exeRow);
    form->addRow("Game name", displayName);
    form->addRow("Twitch category", categoryName);
    form->addRow("Priority", priority);
    form->addRow(active);
    layout->addLayout(form);

    button(layout, "Choose category…", [&] {
        auto selected = pickCategory();
        if (!selected.isEmpty()) {
            choice = selected;
            categoryName->setText(choice["Name"].toString());
            if (displayName->text().trimmed().isEmpty()) displayName->setText(choice["Name"].toString());
        }
    });

    auto *buttons = new QDialogButtonBox(QDialogButtonBox::Save | QDialogButtonBox::Cancel);
    layout->addWidget(buttons);
    connect(buttons, &QDialogButtonBox::rejected, &dialog, &QDialog::reject);
    connect(buttons, &QDialogButtonBox::accepted, &dialog, [&] {
        const auto exeText = executable->text().trimmed();
        auto titleText = displayName->text().trimmed();
        if (titleText.isEmpty() && !exeText.isEmpty()) titleText = defaultGameName(exeText);
        if (exeText.isEmpty() || titleText.isEmpty() || choice["Id"].toString().isEmpty()) {
            QMessageBox::information(&dialog, "Complete this game rule",
                "Choose a game executable, enter a game name, and select a Twitch category.");
            return;
        }

        auto rules = state["Rules"].toObject();
        auto currentEntries = rules["Mappings"].toArray();
        for (int i = 0; i < currentEntries.size(); ++i) {
            if (i == index) continue;
            if (mappingIdentities(currentEntries[i].toObject()).contains(exeText, Qt::CaseInsensitive)) {
                QMessageBox::warning(&dialog, "Game already listed",
                    "Another game entry already uses this executable. Edit that entry instead.");
                return;
            }
        }

        const bool sameExecutable = !old.isEmpty() &&
            exeText.compare(old["ExecutableIdentity"].toString().trimmed(), Qt::CaseInsensitive) == 0;
        QJsonObject updatedEntry{
            {"ExecutableIdentity", exeText},
            {"DisplayName", titleText},
            {"CategoryId", choice["Id"].toString()},
            {"CategoryName", choice["Name"].toString()},
            {"Priority", priority->value()},
            {"Enabled", active->isChecked()}
        };
        if (sameExecutable) {
            if (!old["SteamAppId"].toString().isEmpty())
                updatedEntry["SteamAppId"] = old["SteamAppId"];
            if (old["AdditionalExecutableIdentities"].isArray())
                updatedEntry["AdditionalExecutableIdentities"] = old["AdditionalExecutableIdentities"];
        }

        if (index >= 0 && index < currentEntries.size()) currentEntries.replace(index, updatedEntry);
        else currentEntries.append(updatedEntry);
        rules["Mappings"] = currentEntries;

        auto affectedIdentities = mappingIdentities(old);
        for (const auto &id : mappingIdentities(updatedEntry))
            if (!affectedIdentities.contains(id, Qt::CaseInsensitive)) affectedIdentities << id;

        QJsonArray blacklist;
        for (const auto value : rules["BlacklistedExecutableIdentities"].toArray())
            if (!affectedIdentities.contains(value.toString(), Qt::CaseInsensitive)) blacklist.append(value);
        if (!active->isChecked())
            for (const auto &id : mappingIdentities(updatedEntry)) blacklist.append(id);
        rules["BlacklistedExecutableIdentities"] = blacklist;

        saveRules(rules);
        dialog.accept();
    });
    dialog.exec();
}

void TitlerDock::editScene(int index)
{
    const auto entries = state["Rules"].toObject()["SceneRules"].toArray();
    const auto old = index >= 0 && index < entries.size() ? entries[index].toObject() : QJsonObject{};
    QDialog dialog(this); dialog.setWindowTitle("Scene rule"); dialog.resize(420, 280);
    auto *layout = new QVBoxLayout(&dialog); auto *form = new QFormLayout;
    auto *name = new QLineEdit(old.isEmpty() ? state["ProgramScene"].toString() : old["SceneName"].toString());
    auto *action = new QComboBox; action->addItems({"Pause automation", "Use category"});
    action->setCurrentIndex(old["Action"].toString() == "ForceCategory" ? 1 : 0);
    auto *active = new QCheckBox("Enabled"); active->setChecked(old.isEmpty() || old["Enabled"].toBool());
    QJsonObject choice{{"Id", old["CategoryId"]}, {"Name", old["CategoryName"]}};
    auto *categoryName = label(choice["Name"].toString());
    form->addRow("Scene name", name); form->addRow("Action", action); form->addRow("Category", categoryName); form->addRow(active);
    layout->addLayout(form);
    button(layout, "Choose category…", [&] { auto selected = pickCategory(); if (!selected.isEmpty()) { choice = selected; categoryName->setText(choice["Name"].toString()); } });
    auto *buttons = new QDialogButtonBox(QDialogButtonBox::Save | QDialogButtonBox::Cancel); layout->addWidget(buttons);
    connect(buttons, &QDialogButtonBox::rejected, &dialog, &QDialog::reject);
    connect(buttons, &QDialogButtonBox::accepted, &dialog, [&] {
        if (name->text().trimmed().isEmpty() || (action->currentIndex() == 1 && choice["Id"].toString().isEmpty())) {
            QMessageBox::information(&dialog, "Complete this scene rule", "Enter a scene name and choose a category for the Use category action."); return;
        }
        auto rules = state["Rules"].toObject(); QJsonArray updated;
        for (auto value : rules["SceneRules"].toArray()) {
            const auto existing = value.toObject()["SceneName"].toString();
            if (existing.compare(old["SceneName"].toString(), Qt::CaseInsensitive) == 0) continue;
            if (existing.compare(name->text().trimmed(), Qt::CaseInsensitive) == 0) { QMessageBox::warning(&dialog, "Scene rule already exists", "Edit the existing rule for this scene."); return; }
            updated.append(value);
        }
        updated.append(QJsonObject{{"SceneName", name->text().trimmed()}, {"Action", action->currentIndex() == 0 ? "Suspend" : "ForceCategory"},
            {"CategoryId", choice["Id"]}, {"CategoryName", choice["Name"]}, {"Enabled", active->isChecked()}});
        rules["SceneRules"] = updated; saveRules(rules); dialog.accept();
    });
    dialog.exec();
}
