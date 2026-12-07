using System.Text.Json;
using LampaBox.Core.Models;

namespace LampaBox.Core.Bridge;

/// <summary>
/// Generates the JavaScript bridge injected into Lampa inside WebView2.
/// </summary>
public static class LampaBridgeScript
{
    public static string BuildInitializationScript(AppSettings settings, bool hasExternalPlayer, bool useVirtualBridge = true)
    {
        var torrServerUrl = useVirtualBridge
            ? LocalWebBridgeProxy.TorrServerVirtualOrigin
            : $"http://127.0.0.1:{settings.TorrServerPort}";

        var parserUrl = useVirtualBridge && !string.IsNullOrWhiteSpace(settings.ParserUrl)
            ? LocalWebBridgeProxy.ParserVirtualOrigin
            : settings.ParserUrl;

        var config = new
        {
            autoConfigure = settings.AutoConfigureLampa,
            torrServerUrl,
            parserEnabled = settings.ParserEnabled,
            parserType = settings.ParserType,
            parserUrl,
            parserApiKey = settings.ParserApiKey ?? string.Empty,
            interceptPlayer = hasExternalPlayer && settings.PlayerMode != PlayerMode.BuiltInWeb
        };

        var configJson = JsonSerializer.Serialize(config);

        return $$"""
        (function () {
            if (window.__lampaBoxInitialized) return;
            window.__lampaBoxInitialized = true;

            const cfg = {{configJson}};

            function applyLampaStorage() {
                if (!cfg.autoConfigure) return;
                try {
                    const setKey = (key, val) => {
                        localStorage.setItem(key, typeof val === 'string' ? val : JSON.stringify(val));
                        if (window.Lampa && window.Lampa.Storage && typeof window.Lampa.Storage.set === 'function') {
                            window.Lampa.Storage.set(key, val, true);
                        }
                    };

                    setKey('torrserver_url', cfg.torrServerUrl);
                    setKey('torrserver_use_link', 'one');
                    setKey('parser_use', cfg.parserEnabled);
                    setKey('parser_torrent_type', cfg.parserType || 'jackett');
                    if (cfg.parserUrl) {
                        setKey('jackett_url', cfg.parserUrl);
                    }
                    if (cfg.parserApiKey) {
                        setKey('jackett_key', cfg.parserApiKey);
                    }
                } catch (err) {
                    console.warn('[LampaBox] Failed to sync Lampa storage:', err);
                }
            }

            // Apply immediately before Lampa boots so its initial Storage read picks up local TorrServer & Parser.
            applyLampaStorage();

            function hookPlayer() {
                if (!window.Lampa || !window.Lampa.Player || window.Lampa.Player.__lampaBoxHooked) {
                    return false;
                }

                applyLampaStorage();

                const originalPlay = window.Lampa.Player.play.bind(window.Lampa.Player);
                window.__lampaBoxOriginalPlay = originalPlay;
                window.Lampa.Player.play = function (data) {
                    const shouldIntercept = window.__lampaBoxInterceptPlayer !== undefined
                        ? window.__lampaBoxInterceptPlayer
                        : cfg.interceptPlayer;

                    if (shouldIntercept && data && typeof data.url === 'string' && /^https?:\/\//i.test(data.url) && window.chrome && window.chrome.webview) {
                        try {
                            const startSeconds = data.timeline && typeof data.timeline.time === 'number'
                                ? data.timeline.time
                                : 0;
                            const timelineHash = data.timeline && data.timeline.hash
                                ? String(data.timeline.hash)
                                : '';

                            window.__lampaBoxActiveTimeline = data.timeline || null;
                            window.__lampaBoxLastPlayData = data;

                            window.chrome.webview.postMessage({
                                type: 'play',
                                url: data.url,
                                title: data.title || document.title || 'LampaBox',
                                startSeconds: startSeconds,
                                timelineHash: timelineHash
                            });
                            return;
                        } catch (err) {
                            console.error('[LampaBox] External play handoff failed, falling back to web player:', err);
                        }
                    }

                    return originalPlay(data);
                };

                window.__lampaBoxFallbackPlay = function () {
                    window.__lampaBoxInterceptPlayer = false;
                    if (window.__lampaBoxLastPlayData && window.__lampaBoxOriginalPlay) {
                        const data = window.__lampaBoxLastPlayData;
                        window.__lampaBoxLastPlayData = null;
                        window.__lampaBoxOriginalPlay(data);
                    }
                };

                window.Lampa.Player.__lampaBoxHooked = true;
                return true;
            }

            window.__lampaBoxUpdateProgress = function (timelineHash, timeSeconds, durationSeconds, ended) {
                try {
                    const tl = window.__lampaBoxActiveTimeline;
                    if (tl && typeof tl.handler === 'function' && durationSeconds > 0) {
                        const percent = Math.min(100, Math.max(0, Math.round((timeSeconds / durationSeconds) * 100)));
                        tl.handler(percent, timeSeconds, durationSeconds);
                    }
                    if (ended) {
                        window.__lampaBoxActiveTimeline = null;
                    }
                } catch (err) {
                    console.warn('[LampaBox] Progress sync error:', err);
                }
            };

            window.__lampaBoxSetIntercept = function (enabled) {
                window.__lampaBoxInterceptPlayer = !!enabled;
            };

            if (!hookPlayer()) {
                const timer = setInterval(() => {
                    if (hookPlayer()) {
                        clearInterval(timer);
                    }
                }, 300);
                setTimeout(() => clearInterval(timer), 30000);
            }
        })();
        """;
    }
}
