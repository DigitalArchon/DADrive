// SPDX-License-Identifier: GPL-3.0-or-later
//
// DA Drive's marks in Dolphin: an overlay-icon plugin (KDE's KOverlayIconPlugin) that puts a mark on each item of a
// sync folder: synced, syncing, waiting for your answer, not synced, a problem. The same as DA Drive's Nemo extension,
// in C++, as Dolphin loads only compiled plugins.
//
// It asks DA Drive's sync service over the service's own socket, in a folder only this user can enter, and never makes
// Dolphin wait: Dolphin is answered at once from what is remembered (or with no mark), and the service is asked in turns
// of Dolphin's own event loop, over a socket that is never waited on. An answer not there within a short limit is given
// up. A mark says only what the service said; what it did not say gets none. No thread of its own.
//
// Written into the user's ~/.local/lib/qt6/plugins/kf6/overlayicon by DA Drive (Settings), which also takes it out.

#include <KOverlayIconPlugin>

#include <QByteArray>
#include <QDir>
#include <QFile>
#include <QElapsedTimer>
#include <QHash>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QList>
#include <QLocalSocket>
#include <QPointer>
#include <QSet>
#include <QString>
#include <QStringList>
#include <QTimer>
#include <QUrl>

#include <functional>
#include <optional>

#include <sys/stat.h>
#include <unistd.h>

namespace
{
constexpr int AnswerLimitMs = 2000;
constexpr int FoldersRemembered = 256;
constexpr qint64 LongestWaitMs = 60000;
constexpr qsizetype LongestLine = 8 * 1024 * 1024;
constexpr qsizetype MostUnsent = 1024 * 1024;

const QStringList States = {QStringLiteral("Synced"), QStringLiteral("Syncing"), QStringLiteral("Held"), QStringLiteral("NotSynced"), QStringLiteral("Problem")};

// The name of DA Drive's folders: "dadrive", or "dadrive-test" for the stand-in Drive, by the same rule as DA Drive's.
QString folderName()
{
    return qEnvironmentVariable("DADRIVE_BACKEND") == QLatin1String("test") ? QStringLiteral("dadrive-test") : QStringLiteral("dadrive");
}

QString absoluteOr(const char *variable, const QString &otherwise)
{
    const QString given = qEnvironmentVariable(variable);
    return !given.isEmpty() && QDir::isAbsolutePath(given) ? given : otherwise;
}

QString dataHome()
{
    return absoluteOr("XDG_DATA_HOME", QDir::homePath() + QStringLiteral("/.local/share"));
}

// Where the service listens: the same rule as DA Drive's own.
QString socketPath()
{
    const QString runtime = qEnvironmentVariable("XDG_RUNTIME_DIR");
    if (runtime.isEmpty() || !QDir::isAbsolutePath(runtime)) {
        return dataHome() + QLatin1Char('/') + folderName() + QStringLiteral("/run/daemon.sock");
    }
    return runtime + QLatin1Char('/') + folderName() + QStringLiteral("/daemon.sock");
}

// Whether the socket's folder is this user's, and nobody else's to enter: whoever could put a socket there could tell
// Dolphin anything.
bool isOwnFolder(const QString &socket)
{
    const QByteArray folder = QFile::encodeName(socket.left(socket.lastIndexOf(QLatin1Char('/'))));
    struct stat st {};
    if (::lstat(folder.constData(), &st) != 0) {
        return false;
    }
    return S_ISDIR(st.st_mode) && st.st_uid == ::getuid() && (st.st_mode & 0077) == 0;
}

// The emblem for a state: a file DA Drive writes beside its own data, so that it does not depend on the icon theme.
QString emblemOf(const QString &state)
{
    QString name = state;
    if (state == QLatin1String("NotSynced")) {
        name = QStringLiteral("not-synced");
    }
    return dataHome() + QLatin1Char('/') + folderName() + QStringLiteral("/emblems/dadrive-") + name.toLower() + QStringLiteral(".svg");
}

bool isAtOrBelow(const QString &path, const QString &folder)
{
    return path == folder || path.startsWith(folder + QLatin1Char('/'));
}

QString parentOf(const QString &path)
{
    const qsizetype slash = path.lastIndexOf(QLatin1Char('/'));
    return slash <= 0 ? QStringLiteral("/") : path.left(slash);
}
} // namespace

// One connection to the service, kept open, on a socket that is never waited on: what is sent is handed to Qt, which
// sends it when the socket takes it (a service that takes nothing more is let go of), and what comes is read when Qt
// says it is there. Its events are handed on; a request is answered within a limit, or given up. While the service is
// away it is looked for again after a wait that doubles, up to a minute. It calls back from the event loop only, never
// from within a call made to it.
class Link : public QObject
{
    Q_OBJECT
public:
    using Answer = std::function<void(const std::optional<QJsonValue> &)>;

    explicit Link(QObject *parent = nullptr)
        : QObject(parent)
    {
        m_clock.start();
    }

    bool isConnected() const
    {
        return m_socket != nullptr;
    }

    qint64 retryInMs() const
    {
        return qMax<qint64>(0, m_retryAt - m_clock.elapsed());
    }

    // Connects now if not connected and its wait is over; whether it is (or is getting) connected. A local socket takes
    // the connection at once or not at all: nothing is waited for.
    bool connectNow()
    {
        if (m_socket != nullptr) {
            return true;
        }
        if (m_clock.elapsed() < m_retryAt) {
            return false;
        }
        const QString path = socketPath();
        if (!isOwnFolder(path)) {
            away();
            return false;
        }
        auto *socket = new QLocalSocket(this);
        m_socket = socket;
        m_buffer.clear();
        connect(socket, &QLocalSocket::readyRead, this, &Link::readable);
        connect(socket, &QLocalSocket::disconnected, this, &Link::lost);
        connect(socket, &QLocalSocket::errorOccurred, this, &Link::lost);
        socket->connectToServer(path);
        if (m_socket != socket || socket->state() == QLocalSocket::UnconnectedState) {
            // Refused or not there: lost() has already let it go, or does so now.
            lost();
            return false;
        }
        m_wait = 1000;
        // Only what changes among the items is to be sent unasked, not everything the app is sent.
        if (!send(QJsonObject{{QStringLiteral("id"), 0}, {QStringLiteral("method"), QStringLiteral("watchItems")}})) {
            return false;
        }
        QTimer::singleShot(0, this, [this] {
            Q_EMIT connected();
        });
        return true;
    }

    // Asks the service. answer is called once, from the event loop: with the result, or with nothing if there is none
    // within the limit (the service slow, refusing, or gone). False, and no call, if it could not be asked.
    bool request(const QString &method, const QJsonObject &params, Answer answer)
    {
        if (!connectNow()) {
            return false;
        }
        const int id = ++m_nextId;
        QJsonObject message{{QStringLiteral("id"), id}, {QStringLiteral("method"), method}};
        if (!params.isEmpty()) {
            message.insert(QStringLiteral("params"), params);
        }
        if (!send(message)) {
            return false;
        }
        auto *timer = new QTimer(this);
        timer->setSingleShot(true);
        connect(timer, &QTimer::timeout, this, [this, id] {
            expire(id);
        });
        timer->start(AnswerLimitMs);
        m_waiting.insert(id, Waiting{std::move(answer), timer});
        return true;
    }

Q_SIGNALS:
    void itemsChanged(const QJsonObject &data);
    void connected();
    void disconnectedFromService();

private:
    struct Waiting {
        Answer answer;
        QTimer *timer;
    };

    bool send(const QJsonObject &message)
    {
        if (m_socket == nullptr) {
            return false;
        }
        QByteArray data = QJsonDocument(message).toJson(QJsonDocument::Compact);
        data.append('\n');
        if (m_socket->bytesToWrite() + data.size() > MostUnsent || m_socket->write(data) != data.size()) {
            // A service that takes nothing more is stuck.
            lost();
            return false;
        }
        return true;
    }

    void expire(int id)
    {
        auto it = m_waiting.find(id);
        if (it == m_waiting.end()) {
            return;
        }
        Waiting waiting = it.value();
        m_waiting.erase(it);
        waiting.timer->deleteLater();
        // Given up: the service is told, so that it does not go on with it for nobody.
        if (m_socket != nullptr) {
            send(QJsonObject{{QStringLiteral("givenUp"), id}});
        }
        waiting.answer(std::nullopt);
    }

    void readable()
    {
        QPointer<QLocalSocket> socket = m_socket;
        if (socket == nullptr) {
            return;
        }
        m_buffer.append(socket->readAll());
        QList<QByteArray> lines;
        qsizetype start = 0;
        for (qsizetype end = m_buffer.indexOf('\n'); end >= 0; end = m_buffer.indexOf('\n', start)) {
            lines.append(m_buffer.mid(start, end - start));
            start = end + 1;
        }
        m_buffer.remove(0, start);
        if (m_buffer.size() > LongestLine) {
            lost();
            return;
        }
        for (const QByteArray &line : std::as_const(lines)) {
            if (m_socket != socket) {
                // Let go of while what came was handed on.
                return;
            }
            take(line);
        }
    }

    void take(const QByteArray &line)
    {
        const QJsonDocument document = QJsonDocument::fromJson(line);
        if (!document.isObject()) {
            return;
        }
        const QJsonObject message = document.object();
        if (message.value(QStringLiteral("event")).toString() == QLatin1String("items")) {
            if (message.value(QStringLiteral("data")).isObject()) {
                Q_EMIT itemsChanged(message.value(QStringLiteral("data")).toObject());
            }
            return;
        }
        const QJsonValue id = message.value(QStringLiteral("id"));
        if (!id.isDouble()) {
            return;
        }
        auto it = m_waiting.find(id.toInt());
        if (it == m_waiting.end()) {
            return;
        }
        Waiting waiting = it.value();
        m_waiting.erase(it);
        waiting.timer->stop();
        waiting.timer->deleteLater();
        if (message.contains(QStringLiteral("error"))) {
            waiting.answer(std::nullopt);
        } else {
            waiting.answer(message.value(QStringLiteral("result")));
        }
    }

    // The connection is gone, or let go of: what waits on it is answered with nothing, and the owner told, from the loop.
    void lost()
    {
        QLocalSocket *socket = m_socket;
        if (socket == nullptr) {
            return;
        }
        m_socket = nullptr;
        socket->disconnect(this);
        socket->abort();
        socket->deleteLater();
        away();
        const auto waiting = m_waiting;
        m_waiting.clear();
        for (const Waiting &w : waiting) {
            w.timer->stop();
            w.timer->deleteLater();
            QTimer::singleShot(0, this, [answer = w.answer] {
                answer(std::nullopt);
            });
        }
        QTimer::singleShot(0, this, [this] {
            Q_EMIT disconnectedFromService();
        });
    }

    void away()
    {
        m_retryAt = m_clock.elapsed() + m_wait;
        m_wait = qMin(m_wait * 2, LongestWaitMs);
    }

    QElapsedTimer m_clock;
    QLocalSocket *m_socket = nullptr;
    QByteArray m_buffer;
    int m_nextId = 0;
    QHash<int, Waiting> m_waiting;
    qint64 m_retryAt = 0;
    qint64 m_wait = 1000;
};

// What is remembered of the folders Dolphin has shown: each item's state, by folder, for the last few hundred folders.
// Asked for at once; what is not remembered is asked of the service, one request at a time, in the event loop's turns
// (never within a call from Dolphin), and folderReady is told when it has come, so that Dolphin can be told the marks.
class Marks : public QObject
{
    Q_OBJECT
public:
    explicit Marks(QObject *parent = nullptr)
        : QObject(parent)
        , m_link(new Link(this))
    {
        connect(m_link, &Link::itemsChanged, this, &Marks::itemsChanged);
        connect(m_link, &Link::connected, this, &Marks::forget);
        connect(m_link, &Link::disconnectedFromService, this, &Marks::lost);
    }

    // An item's state, from what is remembered; nothing for no mark. Never waits for the service.
    std::optional<QString> state(const QString &folder, const QString &name)
    {
        m_shown.removeAll(folder);
        m_shown.append(folder);
        while (m_shown.size() > FoldersRemembered) {
            m_shown.removeFirst();
        }
        const auto it = m_folders.constFind(folder);
        if ((it == m_folders.cend() && m_asking != folder) || m_stale.contains(folder)) {
            ask(folder);
        }
        if (it == m_folders.cend()) {
            return std::nullopt;
        }
        touch(folder);
        const auto item = it->constFind(name);
        return item == it->cend() ? std::nullopt : std::optional<QString>(item.value());
    }

    // Whether items of this folder may get a mark: it is in a sync folder, or holds one. While the sync folders are not
    // known yet, so that they are asked for.
    bool concerns(const QString &folder)
    {
        if (m_rootsStale) {
            ask(QString());
        }
        if (!m_roots.has_value()) {
            if (!m_beforeRoots.contains(folder)) {
                m_beforeRoots.append(folder);
                while (m_beforeRoots.size() > FoldersRemembered) {
                    m_beforeRoots.removeFirst();
                }
            }
            return false;
        }
        return concerns(folder, *m_roots);
    }

Q_SIGNALS:
    void folderReady(const QString &folder, const QStringList &names);

private:
    static bool concerns(const QString &folder, const QStringList &roots)
    {
        for (const QString &root : roots) {
            if (isAtOrBelow(folder, root) || parentOf(root) == folder) {
                return true;
            }
        }
        return false;
    }

    void itemsChanged(const QJsonObject &data)
    {
        QStringList folders;
        QStringList below;
        for (const QJsonValue &f : data.value(QStringLiteral("folders")).toArray()) {
            if (f.isString()) {
                folders.append(f.toString());
            }
        }
        for (const QJsonValue &b : data.value(QStringLiteral("below")).toArray()) {
            if (b.isString()) {
                below.append(b.toString());
            }
        }
        if (!below.isEmpty()) {
            m_rootsStale = true;
            ask(QString());
        }
        const QStringList known = m_order;
        for (const QString &folder : known) {
            bool again = folders.contains(folder);
            for (const QString &b : std::as_const(below)) {
                again = again || isAtOrBelow(folder, b);
            }
            if (again) {
                m_stale.insert(folder);
                ask(folder);
            }
        }
    }

    // The service is (back) on a new connection: nothing remembered from before is certain, and what Dolphin has shown
    // is asked for again (but for what is being asked on this connection already).
    void forget()
    {
        const auto folders = m_folders;
        m_folders.clear();
        m_order.clear();
        m_stale.clear();
        m_looking = false;
        if (!m_askingRoots) {
            m_rootsStale = true;
            ask(QString());
        }
        for (const QString &shown : std::as_const(m_shown)) {
            if (shown != m_asking) {
                ask(shown);
            }
        }
        for (auto it = folders.cbegin(); it != folders.cend(); ++it) {
            ready(it.key(), it->keys());
        }
    }

    // The service is gone: no mark stays (nothing says what changes meanwhile), and it is looked for again.
    void lost()
    {
        const auto folders = m_folders;
        m_folders.clear();
        m_order.clear();
        m_stale.clear();
        m_looking = true;
        lookLater();
        for (auto it = folders.cbegin(); it != folders.cend(); ++it) {
            ready(it.key(), it->keys());
        }
    }

    // A folder to ask for; the sync folders are asked for as an empty one.
    void ask(const QString &folder)
    {
        if (!m_queued.contains(folder)) {
            m_queued.insert(folder);
            m_queue.append(folder);
        }
        takeTurn();
    }

    void takeTurn()
    {
        if (!m_turn && !m_busy && !m_queue.isEmpty()) {
            m_turn = true;
            QTimer::singleShot(0, this, &Marks::next);
        }
    }

    void next()
    {
        m_turn = false;
        if (m_busy || m_queue.isEmpty()) {
            return;
        }
        if (!m_link->connectNow()) {
            // Away: looked for again once its wait is over.
            lookLater();
            return;
        }
        const QString folder = m_queue.first();
        bool sent;
        if (folder.isEmpty()) {
            sent = m_link->request(QStringLiteral("syncRoots"), {}, [this](const std::optional<QJsonValue> &answer) {
                rootsCame(answer);
            });
        } else {
            sent = m_link->request(QStringLiteral("itemStates"), QJsonObject{{QStringLiteral("path"), folder}}, [this, folder](const std::optional<QJsonValue> &answer) {
                statesCame(folder, answer);
            });
        }
        if (!sent) {
            lookLater();
            return;
        }
        m_queue.removeFirst();
        m_queued.remove(folder);
        m_busy = true;
        if (folder.isEmpty()) {
            m_askingRoots = true;
            m_rootsStale = false;
        } else {
            m_asking = folder;
            m_stale.remove(folder);
        }
    }

    void rootsCame(const std::optional<QJsonValue> &answer)
    {
        m_busy = false;
        m_askingRoots = false;
        if (answer.has_value() && answer->isArray()) {
            QStringList roots;
            for (const QJsonValue &root : answer->toArray()) {
                const QJsonValue path = root.toObject().value(QStringLiteral("localPath"));
                if (path.isString()) {
                    roots.append(path.toString());
                }
            }
            m_roots = roots;
            // Asked for now; their answers name the items Dolphin is to be told of.
            const QStringList waited = m_beforeRoots;
            m_beforeRoots.clear();
            for (const QString &folder : waited) {
                if (concerns(folder, roots)) {
                    ask(folder);
                }
            }
        } else {
            // Asked again when Dolphin next shows a folder.
            m_rootsStale = true;
        }
        takeTurn();
    }

    void statesCame(const QString &folder, const std::optional<QJsonValue> &answer)
    {
        m_busy = false;
        m_asking.clear();
        takeTurn();
        const QJsonValue items = answer.has_value() ? answer->toObject().value(QStringLiteral("items")) : QJsonValue();
        if (!items.isObject()) {
            // Nothing to go by: the folder keeps no marks it may have had, and is asked again when Dolphin next shows it.
            const auto known = m_folders.take(folder);
            m_order.removeAll(folder);
            m_stale.remove(folder);
            if (!known.isEmpty()) {
                ready(folder, known.keys());
            }
            return;
        }
        QHash<QString, QString> states;
        const QJsonObject object = items.toObject();
        for (auto it = object.begin(); it != object.end(); ++it) {
            const QString state = it.value().toObject().value(QStringLiteral("state")).toString();
            // In a folder with files on demand, where the item's content is, after its state ("Synced|away"): a change of
            // either is a change of its marks.
            const QString availability = it.value().toObject().value(QStringLiteral("availability")).toString();
            if (States.contains(state)) {
                states.insert(it.key(), availability == QLatin1String("away") || availability == QLatin1String("kept") ? state + QLatin1Char('|') + availability : state);
            }
        }
        const auto before = m_folders.value(folder);
        // Only the items whose mark is not what it was: a signal for every one, while a large folder synced, kept
        // Dolphin busy for as long as it went on.
        QSet<QString> names;
        for (auto it = before.cbegin(); it != before.cend(); ++it) {
            if (states.value(it.key()) != it.value()) {
                names.insert(it.key());
            }
        }
        for (auto it = states.cbegin(); it != states.cend(); ++it) {
            if (before.value(it.key()) != it.value()) {
                names.insert(it.key());
            }
        }
        m_folders.insert(folder, states);
        touch(folder);
        while (m_order.size() > FoldersRemembered) {
            const QString gone = m_order.takeFirst();
            m_folders.remove(gone);
            m_stale.remove(gone);
        }
        if (!names.isEmpty()) {
            ready(folder, QStringList(names.cbegin(), names.cend()));
        }
    }

    void touch(const QString &folder)
    {
        m_order.removeAll(folder);
        m_order.append(folder);
    }

    void lookLater()
    {
        if (m_lookPending) {
            return;
        }
        m_lookPending = true;
        QTimer::singleShot(qMax<qint64>(50, m_link->retryInMs()), this, &Marks::lookAgain);
    }

    void lookAgain()
    {
        m_lookPending = false;
        if (m_link->connectNow()) {
            takeTurn();
        } else if (m_looking || !m_queue.isEmpty()) {
            lookLater();
        }
    }

    void ready(const QString &folder, QStringList names)
    {
        names.sort();
        Q_EMIT folderReady(folder, names);
    }

    Link *m_link;
    QHash<QString, QHash<QString, QString>> m_folders;
    QStringList m_order;
    QSet<QString> m_stale;
    QStringList m_queue;
    QSet<QString> m_queued;
    std::optional<QStringList> m_roots;
    bool m_rootsStale = true;
    QStringList m_beforeRoots;
    QStringList m_shown;
    bool m_looking = false;
    bool m_busy = false;
    bool m_askingRoots = false;
    QString m_asking;
    bool m_turn = false;
    bool m_lookPending = false;
};

class DADriveOverlayPlugin : public KOverlayIconPlugin
{
    Q_OBJECT
    Q_PLUGIN_METADATA(IID "dadrive.overlayicon" FILE "dadrive_overlay.json")
public:
    explicit DADriveOverlayPlugin(QObject *parent = nullptr)
        : KOverlayIconPlugin(parent)
        , m_marks(new Marks(this))
    {
        connect(m_marks, &Marks::folderReady, this, [this](const QString &folder, const QStringList &names) {
            for (const QString &name : names) {
                const QString path = folder == QLatin1String("/") ? folder + name : folder + QLatin1Char('/') + name;
                Q_EMIT overlaysChanged(QUrl::fromLocalFile(path), overlaysOf(folder, name));
            }
        });
    }

    // Called by Dolphin for each item it shows, on its own thread: answered from what is remembered, at once.
    QStringList getOverlays(const QUrl &item) override
    {
        if (!item.isLocalFile()) {
            return {};
        }
        QString path = item.toLocalFile();
        while (path.size() > 1 && path.endsWith(QLatin1Char('/'))) {
            path.chop(1);
        }
        const qsizetype slash = path.lastIndexOf(QLatin1Char('/'));
        if (slash < 0 || slash == path.size() - 1) {
            return {};
        }
        const QString folder = slash == 0 ? QStringLiteral("/") : path.left(slash);
        if (!m_marks->concerns(folder)) {
            return {};
        }
        return overlaysOf(folder, path.mid(slash + 1));
    }

private:
    QStringList overlaysOf(const QString &folder, const QString &name)
    {
        const auto state = m_marks->state(folder, name);
        if (!state.has_value()) {
            return {};
        }
        // "Synced", or "Synced|away" in a folder with files on demand: the state's emblem, and where its content is.
        const QStringList parts = state->split(QLatin1Char('|'));
        QStringList overlays{emblemOf(parts.first())};
        if (parts.size() > 1) {
            overlays.append(dataHome() + QLatin1Char('/') + folderName() + QStringLiteral("/emblems/dadrive-") + parts.at(1) + QStringLiteral(".svg"));
        }
        return overlays;
    }

    Marks *m_marks;
};

#include "dadrive_overlay.moc"
