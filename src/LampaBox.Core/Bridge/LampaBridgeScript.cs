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
            : LocalWebBridgeProxy.GetEffectiveTorrServerBaseUrl(settings);

        var parserUrl = useVirtualBridge && !string.IsNullOrWhiteSpace(settings.ParserUrl)
            ? LocalWebBridgeProxy.ParserVirtualOrigin
            : settings.ParserUrl;

        var config = new
        {
            autoConfigure = settings.AutoConfigureLampa,
            forceBridgeSettings = settings.ForceBridgeSettings,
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

            const LEGACY_OR_DEAD_URLS = new Set([
                'https://jacred.xyz', 'http://jacred.xyz', 'jacred.xyz',
                'https://jac.red', 'http://jac.red', 'jac.red'
            ]);

            function isEmptyOrLegacy(val, legacyMatches) {
                if (val === null || val === undefined) return true;
                const s = String(val).trim().replace(/^"|"$/g, '').replace(/\/+$/, '');
                if (!s) return true;
                return legacyMatches && legacyMatches.has(s.toLowerCase());
            }

            function setLampaKey(key, val) {
                localStorage.setItem(key, typeof val === 'string' ? val : JSON.stringify(val));
                if (window.Lampa && window.Lampa.Storage && typeof window.Lampa.Storage.set === 'function') {
                    window.Lampa.Storage.set(key, val, true);
                }
            }

            function applyLampaStorage(forceOverride) {
                if (!cfg.autoConfigure) return;
                try {
                    const force = !!forceOverride || !!cfg.forceBridgeSettings;

                    const curTorr = localStorage.getItem('torrserver_url');
                    if (force || isEmptyOrLegacy(curTorr, new Set(['http://127.0.0.1:8090', 'http://localhost:8090']))) {
                        setLampaKey('torrserver_url', cfg.torrServerUrl);
                    }

                    const curLink = localStorage.getItem('torrserver_use_link');
                    if (force || isEmptyOrLegacy(curLink, null)) {
                        setLampaKey('torrserver_use_link', 'one');
                    }

                    const curParserUse = localStorage.getItem('parser_use');
                    if (force || curParserUse === null || curParserUse === undefined || curParserUse === '') {
                        setLampaKey('parser_use', cfg.parserEnabled);
                    }

                    const curParserType = localStorage.getItem('parser_torrent_type');
                    if (force || isEmptyOrLegacy(curParserType, null)) {
                        setLampaKey('parser_torrent_type', cfg.parserType || 'jackett');
                    }

                    const curJackett = localStorage.getItem('jackett_url');
                    if (cfg.parserUrl && (force || isEmptyOrLegacy(curJackett, LEGACY_OR_DEAD_URLS))) {
                        setLampaKey('jackett_url', cfg.parserUrl);
                    }

                    if (cfg.parserApiKey && (force || isEmptyOrLegacy(localStorage.getItem('jackett_key'), null))) {
                        setLampaKey('jackett_key', cfg.parserApiKey);
                    }
                } catch (err) {
                    console.warn('[LampaBox] Failed to sync Lampa storage:', err);
                }
            }

            // Seed unset / legacy keys immediately before Lampa boots while preserving user's manual Bylampa choices.
            applyLampaStorage(false);

            function sanitizePlaylist(list) {
                if (!Array.isArray(list)) return [];
                const items = [];
                for (let i = 0; i < list.length; i++) {
                    const entry = list[i];
                    if (entry && typeof entry.url === 'string' && /^https?:\/\//i.test(entry.url)) {
                        items.push({
                            url: entry.url,
                            title: entry.title || ('Серия ' + (i + 1))
                        });
                    }
                }
                return items;
            }

            function hookPlayer() {
                if (!window.Lampa || !window.Lampa.Player || window.Lampa.Player.__lampaBoxHooked) {
                    return false;
                }

                applyLampaStorage(false);

                if (typeof window.Lampa.Player.playlist === 'function') {
                    const originalPlaylist = window.Lampa.Player.playlist.bind(window.Lampa.Player);
                    window.Lampa.Player.playlist = function (list) {
                        window.__lampaBoxLastPlaylist = sanitizePlaylist(list);
                        return originalPlaylist(list);
                    };
                }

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

                            const playlist = Array.isArray(window.__lampaBoxLastPlaylist) ? window.__lampaBoxLastPlaylist : [];
                            let playlistIndex = playlist.findIndex(p => p.url === data.url);
                            if (playlistIndex < 0) playlistIndex = 0;

                            window.chrome.webview.postMessage({
                                type: 'play',
                                url: data.url,
                                title: data.title || document.title || 'LampaBox',
                                startSeconds: startSeconds,
                                timelineHash: timelineHash,
                                playlist: playlist.length > 1 ? playlist : null,
                                playlistIndex: playlistIndex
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

            window.__lampaBoxApplyConfigNow = function () {
                applyLampaStorage(true);
            };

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
