// SPDX-License-Identifier: GPL-3.0-or-later
//
// For the plugin's tests: loads it as Dolphin does (QPluginLoader, then KOverlayIconPlugin) and drives it from stdin.
//   get <path>   prints  got {"path": ..., "overlays": [...], "micros": <how long the call took>}
// and every overlaysChanged the plugin sends prints  changed {"path": ..., "overlays": [...]}. Ends when stdin does.

#include <KOverlayIconPlugin>

#include <QCoreApplication>
#include <QElapsedTimer>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QPluginLoader>
#include <QSocketNotifier>
#include <QUrl>

#include <cstdio>
#include <unistd.h>

namespace
{
void print(const char *what, const QUrl &url, const QStringList &overlays, qint64 micros = -1)
{
    QJsonObject line{{QStringLiteral("path"), url.toLocalFile()}, {QStringLiteral("overlays"), QJsonArray::fromStringList(overlays)}};
    if (micros >= 0) {
        line.insert(QStringLiteral("micros"), micros);
    }
    const QByteArray text = QByteArray(what) + ' ' + QJsonDocument(line).toJson(QJsonDocument::Compact) + '\n';
    if (::write(STDOUT_FILENO, text.constData(), static_cast<size_t>(text.size())) != text.size()) {
        QCoreApplication::exit(3);
    }
}
} // namespace

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    if (argc != 2) {
        std::fprintf(stderr, "Usage: overlay_host <plugin.so>\n");
        return 2;
    }
    QPluginLoader loader(QString::fromLocal8Bit(argv[1]));
    auto *plugin = qobject_cast<KOverlayIconPlugin *>(loader.instance());
    if (plugin == nullptr) {
        std::fprintf(stderr, "not loaded: %s\n", qPrintable(loader.errorString()));
        return 1;
    }
    QObject::connect(plugin, &KOverlayIconPlugin::overlaysChanged, &app, [](const QUrl &url, const QStringList &overlays) {
        print("changed", url, overlays);
    });

    QByteArray input;
    QSocketNotifier notifier(STDIN_FILENO, QSocketNotifier::Read);
    QObject::connect(&notifier, &QSocketNotifier::activated, &app, [&] {
        char buffer[4096];
        const ssize_t n = ::read(STDIN_FILENO, buffer, sizeof buffer);
        if (n <= 0) {
            notifier.setEnabled(false);
            QCoreApplication::quit();
            return;
        }
        input.append(buffer, n);
        for (qsizetype end = input.indexOf('\n'); end >= 0; end = input.indexOf('\n')) {
            const QByteArray line = input.left(end);
            input.remove(0, end + 1);
            if (line.startsWith("get ")) {
                const QUrl url = QUrl::fromLocalFile(QString::fromUtf8(line.mid(4)));
                QElapsedTimer timer;
                timer.start();
                const QStringList overlays = plugin->getOverlays(url);
                print("got", url, overlays, timer.nsecsElapsed() / 1000);
            }
        }
    });
    return app.exec();
}
