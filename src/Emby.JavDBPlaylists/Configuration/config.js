define([], function () {
    'use strict';

    // 验证码 UI 有两处：管理员「JavDB 账号」节，和普通用户自己的 profile 节。
    // 多用户模式下普通用户看不到管理节，但他们的账号同样要过验证码 ——
    // 只在一处放 UI 的话，普通用户的同步会永远卡在「需要重新授权」。
    //
    // username/password 是同一区块里的账号输入框：取码/登录都要把它们带上，
    // 因为「填账号 → 过码 → 保存」是用户的自然顺序，中间那次请求还没落盘。
    var CAPTCHA_SCOPES = {
        admin: {
            img: 'imgJavdbCaptcha', input: 'txtJavdbCaptcha', result: 'javdbLoginResult',
            username: 'txtJavdbUsername', password: 'txtJavdbPassword'
        },
        profile: {
            img: 'imgProfileCaptcha', input: 'txtProfileCaptcha', result: 'profileLoginResult',
            username: 'txtProfileUsername', password: 'txtProfilePassword'
        }
    };

    // 1x1 透明 GIF。图片位在「还没拉到图」时用它占位，
    // 避免 <img> 没有 src 时浏览器画出那个破图图标（用户看到的就是「无法显示验证码」）。
    var EMPTY_IMAGE = 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7';

    // Emby 4.10 的插件配置页必须声明 data-controller，否则视图会一直带 page-hidden 不显示。
    // 页面 HTML 里的内联 <script> 是通过 innerHTML 插入的，浏览器不会执行，
    // 所以所有交互逻辑必须放在这个 AMD 控制器里。
    function JavdbPlaylistsConfigController(view, params) {
        this.view = view;
        this.params = params || {};
        this.pluginId = '6f1c8a52-9b3e-4d7a-9c21-3a5f8e2d4b70';
        this.listSourceNames = ['Collected', 'Mine', 'Both', 'Manual'];
        this.updateModeNames = ['Incremental', 'Rebuild'];
        this.libraryListLoaded = false;
        this.me = null;
        this.users = [];
        this.profilesById = {};
        this.selectedUserId = '';
        // 每个作用域当前的 captcha_key。key 是一次性的，登录后再提交同一个 key 必被判错。
        this.captchaKeys = {};
        // 每个作用域是否已经拉过图：避免打开页面、切换用户时反复消耗 captcha_key。
        this.captchaLoaded = {};
        this.collectionTypeLabels = {
            movies: '电影',
            tvshows: '剧集',
            music: '音乐',
            homevideos: '家庭视频',
            musicvideos: 'MV',
            boxsets: '合集',
            books: '图书',
            mixed: '混合',
            playlists: '播放列表'
        };

        this._bindEvents();
    }

    JavdbPlaylistsConfigController.prototype.$ = function (id) {
        return this.view.querySelector('#' + id);
    };

    JavdbPlaylistsConfigController.prototype._bindEvents = function () {
        var self = this;

        var form = this.$('JavdbPlaylistsForm');
        if (form) {
            form.addEventListener('submit', function (e) {
                e.preventDefault();
                if (self.me && self.me.user && self.me.user.isAdmin) {
                    self.saveConfig();
                } else {
                    self.saveProfile();
                }
                return false;
            });
        }

        this._on('btnTestConnection', function () { self.testConnection(); });

        this._on('btnJavdbLogin', function () { self.submitJavdbLogin('admin'); });
        this._on('btnProfileLogin', function () { self.submitJavdbLogin('profile'); });

        Object.keys(CAPTCHA_SCOPES).forEach(function (scope) {
            var img = self.$(CAPTCHA_SCOPES[scope].img);
            if (!img) {
                return;
            }

            img.addEventListener('click', function () { self.loadJavdbCaptcha(scope); });

            // 兜底：data: 内嵌图被浏览器策略拦掉、或图片本身解不开时，
            // 页面会留一个破图图标（用户看到的就是「无法显示验证码」）。
            // 这里退回占位状态并给出可执行提示，而不是让用户对着裂图猜。
            img.addEventListener('error', function () {
                if (!img.getAttribute('src') || img.getAttribute('src') === EMPTY_IMAGE) {
                    return;
                }
                self.setCaptchaPlaceholder(img);
                self.setJavdbLoginResult(scope, 'warn',
                    '浏览器没能显示这张验证码图，点图片可以重新获取。');
            });

            self.setCaptchaPlaceholder(img);
        });

        this._on('btnRefreshStatus', function () { self.loadStatus(); });
        this._on('btnCheckUpdate', function () { self.checkUpdate(); });
        this._on('btnLibraryAll', function () { self.setAllLibraries(true); });
        this._on('btnLibraryNone', function () { self.setAllLibraries(false); });
        this._on('btnLibraryReload', function () {
            self.loadLibraries(self.collectLibraryIds().join(','));
        });

        this._on('btnProfileReload', function () { self.loadIdentity(); });
        this._on('btnProfileSave', function () { self.saveProfile(); });
        this._on('btnProfileDelete', function () { self.deleteProfile(); });

        var userSelect = this.$('selProfileUser');
        if (userSelect) {
            userSelect.addEventListener('change', function () {
                self.selectProfileUser(userSelect.value);
            });
        }

        var visibilitySelect = this.$('selProfileVisibility');
        if (visibilitySelect) {
            visibilitySelect.addEventListener('change', function () {
                self.updateSharedUsersVisibility();
            });
        }
    };

    JavdbPlaylistsConfigController.prototype._on = function (id, handler) {
        var el = this.$(id);
        if (el) {
            el.addEventListener('click', handler);
        }
    };

    // ── 基础读写 ────────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.setValue = function (id, value) {
        var el = this.$(id);
        if (el) {
            el.value = value === null || value === undefined ? '' : value;
        }
    };

    JavdbPlaylistsConfigController.prototype.getValue = function (id) {
        var el = this.$(id);
        return el ? el.value : '';
    };

    JavdbPlaylistsConfigController.prototype.getInt = function (id, fallback) {
        var raw = parseInt(this.getValue(id), 10);
        return isNaN(raw) ? fallback : raw;
    };

    JavdbPlaylistsConfigController.prototype.setChecked = function (id, value) {
        var el = this.$(id);
        if (el) {
            el.checked = !!value;
        }
    };

    JavdbPlaylistsConfigController.prototype.isChecked = function (id) {
        var el = this.$(id);
        return !!(el && el.checked);
    };

    JavdbPlaylistsConfigController.prototype.readEnum = function (value, names) {
        if (typeof value === 'number') {
            return names[value] || names[0];
        }

        if (typeof value === 'string') {
            if (names.indexOf(value) >= 0) {
                return value;
            }

            var num = parseInt(value, 10);
            if (!isNaN(num)) {
                return names[num] || names[0];
            }
        }

        return names[0];
    };

    // ── 加载与保存 ──────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.loadConfig = function () {
        var self = this;
        if (!self.me || !self.me.user || !self.me.user.isAdmin) {
            return;
        }
        Dashboard.showLoadingMsg();

        ApiClient.getPluginConfiguration(self.pluginId).then(function (config) {
            config = config || {};

            self.setValue('txtJavdbBaseUrl', config.JavdbBaseUrl);
            self.setValue('txtJavdbUsername', config.JavdbUsername);
            self.setValue('txtJavdbPassword', config.JavdbPassword);
            self.setValue('selListSource', self.readEnum(config.ListSource, self.listSourceNames));
            self.setValue('txtManualListIds', config.ManualListIds);
            self.setValue('txtIncludeListIds', config.IncludeListIds);
            self.setValue('txtExcludeListIds', config.ExcludeListIds);
            self.setValue('txtIncludeNameKeywords', config.IncludeNameKeywords);
            self.setValue('txtExcludeNameKeywords', config.ExcludeNameKeywords);
            self.setValue('txtMaxListsPerRun', config.MaxListsPerRun);
            self.setValue('txtMaxPagesPerList', config.MaxPagesPerList);
            self.setValue('txtAuthMinDelay', config.AuthRequestMinDelaySeconds);
            self.setValue('txtAuthMaxDelay', config.AuthRequestMaxDelaySeconds);
            self.setValue('txtAnonMinDelay', config.AnonymousRequestMinDelayMs);
            self.setValue('txtAnonMaxDelay', config.AnonymousRequestMaxDelayMs);
            self.setValue('txtRateLimitCooldown', config.RateLimitCooldownMinutes);
            self.setValue('txtBannedCooldown', config.BannedCooldownMinutes);
            self.setValue('txtPlaylistNameTemplate', config.PlaylistNameTemplate);
            self.setValue('selUpdateMode', self.readEnum(config.UpdateMode, self.updateModeNames));
            self.setChecked('chkMergeSingle', config.MergeIntoSinglePlaylist);
            self.setValue('txtMergedPlaylistName', config.MergedPlaylistName);
            self.setValue('txtPlaylistOwner', config.PlaylistOwnerUser);
            self.setValue('txtEmbyConcurrency', config.EmbySearchConcurrency);
            self.setValue('txtIndexPageSize', config.IndexPageSize === 0 ? 0 : (config.IndexPageSize || 20000));
            self.setValue('txtIndexPageDelayMs', config.IndexPageDelayMs === 0 ? 0 : (config.IndexPageDelayMs || 150));
            self.setChecked('chkUseLibraryIndex', config.UseLibraryIndex !== false);
            self.setChecked('chkMultipleVersions', config.MatchMultipleVersions);
            self.setChecked('chkSkipUnchanged', config.SkipUnchangedPlaylists);
            self.setChecked('chkDryRun', config.DryRun);
            self.setChecked('chkVerboseLog', config.VerboseMatchingLog);
            self.setValue('txtMaxRunMinutes', config.MaxRunMinutes);
            self.setValue('txtAbortAfterFailures', config.AbortAfterConsecutiveFailures);
            self.setChecked('chkAutoUpdate', config.AutoUpdateEnabled !== false);
            self.setChecked('chkAutoUpdateRestart', config.AutoUpdateRestart !== false);
            self.setValue('txtAutoUpdateHours', config.AutoUpdateCheckHours || 6);
            self.setValue('txtUpdateRepository', config.UpdateRepository);
            self.setValue('txtUpdateApiBaseUrl', config.UpdateApiBaseUrl);
            self.setValue('selUpdateCheckMode', config.UpdateCheckMode || 'auto');
            self.setValue('txtUpdateWebBaseUrl', config.UpdateWebBaseUrl || 'https://github.com');
            self.setValue('txtUpdateAssetName', config.UpdateAssetName || 'Emby.JavDBPlaylists.dll');
            self.setChecked('chkMultiUser', config.EnableMultiUserPlaylists === true);
            self.setChecked('chkSelfService', config.AllowUserSelfService !== false);
            self.setValue('selDefaultVisibility', self.readEnum(
                config.DefaultUserVisibility,
                ['Private', 'Shared', 'Public']));

            self.loadLibraries(config.SearchLibraryIds);
            self.loadUpdateStatus();
            // 打开页面就取一张验证码：用户要点「登录并保存」时图已经在了。
            self.ensureJavdbCaptcha('admin');
            Dashboard.hideLoadingMsg();
        }, function () {
            Dashboard.hideLoadingMsg();
        });
    };

    JavdbPlaylistsConfigController.prototype.saveConfig = function () {
        var self = this;
        if (!self.me || !self.me.user || !self.me.user.isAdmin) {
            self.saveProfile();
            return false;
        }
        Dashboard.showLoadingMsg();

        ApiClient.getPluginConfiguration(self.pluginId).then(function (config) {
            config.JavdbBaseUrl = self.getValue('txtJavdbBaseUrl').trim();
            config.JavdbUsername = self.getValue('txtJavdbUsername').trim();
            config.JavdbPassword = self.getValue('txtJavdbPassword');
            config.ListSource = self.getValue('selListSource');
            config.ManualListIds = self.getValue('txtManualListIds').trim();
            config.IncludeListIds = self.getValue('txtIncludeListIds').trim();
            config.ExcludeListIds = self.getValue('txtExcludeListIds').trim();
            config.IncludeNameKeywords = self.getValue('txtIncludeNameKeywords').trim();
            config.ExcludeNameKeywords = self.getValue('txtExcludeNameKeywords').trim();
            config.MaxListsPerRun = self.getInt('txtMaxListsPerRun', 30);
            config.MaxPagesPerList = self.getInt('txtMaxPagesPerList', 50);
            config.AuthRequestMinDelaySeconds = self.getInt('txtAuthMinDelay', 12);
            config.AuthRequestMaxDelaySeconds = self.getInt('txtAuthMaxDelay', 20);
            config.AnonymousRequestMinDelayMs = self.getInt('txtAnonMinDelay', 1500);
            config.AnonymousRequestMaxDelayMs = self.getInt('txtAnonMaxDelay', 3500);
            config.RateLimitCooldownMinutes = self.getInt('txtRateLimitCooldown', 10);
            config.BannedCooldownMinutes = self.getInt('txtBannedCooldown', 60);
            config.PlaylistNameTemplate = self.getValue('txtPlaylistNameTemplate').trim();
            config.UpdateMode = self.getValue('selUpdateMode');
            config.MergeIntoSinglePlaylist = self.isChecked('chkMergeSingle');
            config.MergedPlaylistName = self.getValue('txtMergedPlaylistName').trim();
            config.PlaylistOwnerUser = self.getValue('txtPlaylistOwner').trim();
            config.EmbySearchConcurrency = self.getInt('txtEmbyConcurrency', 4);
            config.IndexPageSize = self.getInt('txtIndexPageSize', 20000);
            config.IndexPageDelayMs = self.getInt('txtIndexPageDelayMs', 150);
            config.UseLibraryIndex = self.isChecked('chkUseLibraryIndex');
            config.MatchMultipleVersions = self.isChecked('chkMultipleVersions');
            config.SkipUnchangedPlaylists = self.isChecked('chkSkipUnchanged');
            config.DryRun = self.isChecked('chkDryRun');
            config.VerboseMatchingLog = self.isChecked('chkVerboseLog');
            config.MaxRunMinutes = self.getInt('txtMaxRunMinutes', 240);
            config.AbortAfterConsecutiveFailures = self.getInt('txtAbortAfterFailures', 3);
            config.AutoUpdateEnabled = self.isChecked('chkAutoUpdate');
            config.AutoUpdateRestart = self.isChecked('chkAutoUpdateRestart');
            config.AutoUpdateCheckHours = self.getInt('txtAutoUpdateHours', 6);
            config.UpdateRepository = self.getValue('txtUpdateRepository').trim();
            config.UpdateApiBaseUrl = self.getValue('txtUpdateApiBaseUrl').trim();
            config.UpdateCheckMode = self.getValue('selUpdateCheckMode') || 'auto';
            config.UpdateWebBaseUrl = self.getValue('txtUpdateWebBaseUrl').trim();
            config.UpdateAssetName = self.getValue('txtUpdateAssetName').trim();
            config.EnableMultiUserPlaylists = self.isChecked('chkMultiUser');
            config.AllowUserSelfService = self.isChecked('chkSelfService');
            config.DefaultUserVisibility = self.getValue('selDefaultVisibility');

            // 媒体库列表没读到时不要覆盖，避免把已有范围清空。
            if (self.libraryListLoaded) {
                config.SearchLibraryIds = self.collectLibraryIds().join(',');
            }

            ApiClient.updatePluginConfiguration(self.pluginId, config).then(function (result) {
                Dashboard.processPluginConfigurationUpdateResult(result);
                // 刷新「当前正在看的那个对象」的状态：管理员在看某个用户时不要跳回总览。
                self.loadStatus(self.selectedUserId || null);
            }, function () {
                Dashboard.hideLoadingMsg();
                Dashboard.alert('保存失败，请查看 Emby 日志。');
            });
        }, function () {
            Dashboard.hideLoadingMsg();
        });

        return false;
    };

    // ── 搜索范围（媒体库勾选） ──────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.loadLibraries = function (savedIds) {
        var self = this;
        var box = self.$('libraryList');
        self.libraryListLoaded = false;

        if (box) {
            box.innerHTML = '<span class="jp-note">读取媒体库…</span>';
        }

        ApiClient.getJSON(ApiClient.getUrl('Library/VirtualFolders')).then(function (folders) {
            self.libraryListLoaded = true;
            self.renderLibraries(folders || [], savedIds || '');
        }, function () {
            // 列表没读到就不要在保存时覆盖配置，否则会把已有的搜索范围清空。
            if (box) {
                box.innerHTML = '<span class="jp-warn">读取媒体库失败。请确认当前账号是管理员。' +
                    '（保存时不会改动搜索范围）</span>';
            }
        });
    };

    JavdbPlaylistsConfigController.prototype.renderLibraries = function (folders, savedIds) {
        var self = this;
        var box = self.$('libraryList');
        if (!box) {
            return;
        }

        var selected = {};
        String(savedIds).split(/[,\s;]+/).forEach(function (id) {
            if (id) {
                selected[id.toLowerCase()] = true;
            }
        });

        if (!folders.length) {
            box.innerHTML = '<span class="jp-note">Emby 里还没有任何媒体库。</span>';
            self.updateLibraryHint(0, 0);
            return;
        }

        var known = {};
        var html = folders.map(function (folder) {
            var id = String(folder.ItemId || '').toLowerCase();
            if (!id) {
                return '';
            }

            known[id] = true;
            var typeLabel = self.collectionTypeLabels[folder.CollectionType] || folder.CollectionType || '未知';
            return '<label><input type="checkbox" is="emby-checkbox" value="' + id + '"' +
                (selected[id] ? ' checked' : '') + ' />' +
                '<span>' + self.escapeHtml(folder.Name || id) +
                ' <span class="jp-note">' + self.escapeHtml(typeLabel) + '</span></span></label>';
        }).join('');

        var missing = Object.keys(selected).filter(function (id) {
            return !known[id];
        }).length;

        box.innerHTML = html + (missing > 0
            ? '<div class="jp-warn" style="grid-column:1/-1;">有 ' + missing +
              ' 个已保存的库在 Emby 里找不到（可能已被删除），保存后会从配置里移除。</div>'
            : '');

        self.updateLibraryHint(self.countSelectedLibraries(), folders.length);
    };

    JavdbPlaylistsConfigController.prototype.libraryCheckboxes = function () {
        var box = this.$('libraryList');
        return box ? Array.prototype.slice.call(box.querySelectorAll('input[type="checkbox"]')) : [];
    };

    JavdbPlaylistsConfigController.prototype.countSelectedLibraries = function () {
        return this.libraryCheckboxes().filter(function (el) { return el.checked; }).length;
    };

    JavdbPlaylistsConfigController.prototype.collectLibraryIds = function () {
        return this.libraryCheckboxes()
            .filter(function (el) { return el.checked; })
            .map(function (el) { return el.value; });
    };

    JavdbPlaylistsConfigController.prototype.setAllLibraries = function (flag) {
        this.libraryCheckboxes().forEach(function (el) { el.checked = flag; });
        this.updateLibraryHint(this.countSelectedLibraries(), this.libraryCheckboxes().length);
    };

    JavdbPlaylistsConfigController.prototype.updateLibraryHint = function (selectedCount, total) {
        var hint = this.$('libraryScopeHint');
        if (!hint) {
            return;
        }

        hint.textContent = selectedCount === 0
            ? '当前：搜索全库（共 ' + total + ' 个）'
            : '当前：' + selectedCount + ' / ' + total + ' 个库';
    };

    // ── 运行状态 ────────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.loadStatus = function (userId) {
        var self = this;
        var hint = self.$('statusHint');
        if (hint) {
            hint.textContent = '读取中…';
        }

        var url = 'JavdbPlaylists/Status';
        if (userId) {
            url += '?UserId=' + encodeURIComponent(userId);
        }

        ApiClient.getJSON(ApiClient.getUrl(url)).then(function (status) {
            if (hint) {
                hint.textContent = '';
            }
            self.renderStatus(status);
        }, function () {
            if (hint) {
                hint.textContent = '状态读取失败（插件可能尚未初始化）';
            }
        });
    };

    JavdbPlaylistsConfigController.prototype.renderStatus = function (status) {
        var self = this;
        var box = self.$('statusBox');
        var rows = self.$('statusTableBody');

        if (!box) {
            return;
        }

        if (!status || !status.ok) {
            box.innerHTML = '<span class="jp-warn">' + self.escapeHtml((status && status.message) || '暂无状态') + '</span>';
            if (rows) {
                rows.innerHTML = '';
            }
            return;
        }

        var parts = [];

        if (status.running) {
            parts.push('<div class="jp-ok">正在运行…</div>');
        }

        // 冷却截止时间可能已经过去（state.json 里的值要等下一次运行/登录才被清掉），
        // 这里必须自己判一次，否则页面会一直挂着一条「预计 昨天 21:00 恢复」。
        if (status.cooldown && status.cooldown.untilUtc) {
            var untilMs = Date.parse(status.cooldown.untilUtc);
            if (!isNaN(untilMs) && untilMs > Date.now()) {
                parts.push('<div class="jp-warn">冷却中：' + self.escapeHtml(status.cooldown.reason || '') +
                    '，预计 ' + self.formatDate(status.cooldown.untilUtc) + ' 恢复</div>');
            }
        }

        var run = status.lastRun;
        if (run) {
            parts.push('<div>' + self.escapeHtml(run.trigger || '-') + ' · ' +
                self.formatDate(run.startedUtc) + ' → ' + self.formatDate(run.finishedUtc) + '</div>');
            parts.push('<div>' +
                self.escapeHtml(run.status || '-') + ' · 清单 ' + (run.listsSucceeded || 0) + ' 成功 / ' +
                (run.listsSkipped || 0) + ' 跳过 / ' + (run.listsFailed || 0) + ' 失败 · 番号 ' +
                (run.codesMatched || 0) + '/' + (run.codesTotal || 0) + ' 命中 · 加入 ' +
                (run.itemsAdded || 0) + ' 项</div>');

            if (run.message) {
                parts.push('<div class="jp-warn">' + self.escapeHtml(run.message) + '</div>');
            }
        } else {
            parts.push('<div>还没有运行记录。</div>');
        }

        var rate = status.rateLimit;
        if (rate) {
            parts.push('<div>限流：登录态 ' + rate.authMinSeconds + '-' + rate.authMaxSeconds +
                ' 秒 / 匿名 ' + rate.anonymousMinMs + '-' + rate.anonymousMaxMs + ' 毫秒</div>');
        }

        box.innerHTML = parts.join('');

        if (!rows) {
            return;
        }

        if (!status.playlists || status.playlists.length === 0) {
            rows.innerHTML = '<tr><td colspan="5">还没有同步过任何清单。</td></tr>';
            return;
        }

        rows.innerHTML = status.playlists.map(function (p) {
            var statusText = p.lastStatus || '-';
            var cls = statusText === 'success' ? 'jp-ok' : (statusText === 'failed' ? 'jp-warn' : '');
            // 管理员在「多用户总览」下看到的是所有人的清单，必须标出归属，
            // 否则两个用户收藏了同一个 JavDB 清单时会出现两行看起来一样的记录。
            var ownerHtml = p.ownerUserName
                ? '<br><span class="jp-note">归属：' + self.escapeHtml(p.ownerUserName) + '</span>'
                : '';
            return '<tr>' +
                '<td>' + self.escapeHtml(p.listName || p.listId) + ownerHtml +
                '<br><span class="jp-note">' + self.escapeHtml(p.listId) + '</span></td>' +
                '<td class="' + cls + '">' + self.escapeHtml(statusText) + '</td>' +
                '<td>' + (p.codeCount || 0) + '</td>' +
                '<td>' + self.formatDate(p.lastSyncUtc) + '</td>' +
                '<td>' + self.escapeHtml(p.lastError || '') + '</td>' +
                '</tr>';
        }).join('');
    };

    JavdbPlaylistsConfigController.prototype.formatDate = function (value) {
        if (!value) {
            return '—';
        }

        try {
            return new Date(value).toLocaleString();
        } catch (e) {
            return value;
        }
    };

    JavdbPlaylistsConfigController.prototype.escapeHtml = function (value) {
        if (value === null || value === undefined) {
            return '';
        }

        return String(value)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    };

    // ── 验证码登录 ──────────────────────────────────────────────────────
    //
    // 源站自 2026-12 起登录强制图形验证码。后台任务没有人工介入的可能，
    // 所以验证码只在配置页过一次，换到的 token 由插件落盘（tokens/ 目录），
    // 定时任务之后一直复用它，直到源站作废（例如同一账号在手机 App 登录把它顶掉）。
    //
    // key 是一次性的：任何一次提交失败（哪怕串本身写对了）都必须换新图。
    // 因此这里不在同一个 key 上做「大小写/AI 纠错」式的重试，那只会白烧一次登录机会。

    JavdbPlaylistsConfigController.prototype.captchaElements = function (scope) {
        var map = CAPTCHA_SCOPES[scope] || CAPTCHA_SCOPES.admin;
        return {
            img: this.$(map.img),
            input: this.$(map.input),
            result: this.$(map.result),
            username: this.$(map.username),
            password: this.$(map.password)
        };
    };

    // 把这一区块里「还没保存」的账号密码取出来，随取码/登录请求一起发给服务端。
    // 留空就不带：服务端会用已保存的配置（密码框留空 = 沿用旧密码）。
    JavdbPlaylistsConfigController.prototype.captchaCredentials = function (scope) {
        var els = this.captchaElements(scope);
        var payload = {};
        var user = els.username && els.username.value ? els.username.value.trim() : '';
        var pass = els.password && els.password.value ? els.password.value.trim() : '';
        if (user) {
            payload.Username = user;
        }
        if (pass) {
            payload.Password = pass;
        }
        return payload;
    };

    // 图片位回到「待加载」状态：占位像素 + 斜纹底，不显示破图图标。
    JavdbPlaylistsConfigController.prototype.setCaptchaPlaceholder = function (img) {
        if (!img) {
            return;
        }
        img.src = EMPTY_IMAGE;
        img.classList.add('jp-captcha-pending');
    };

    JavdbPlaylistsConfigController.prototype.setJavdbLoginResult = function (scope, level, text) {
        var el = this.captchaElements(scope).result;
        if (!el) {
            return;
        }

        el.className = level === 'ok' ? 'jp-ok' : (level === 'warn' ? 'jp-warn' : 'jp-note');
        el.textContent = text || '';
    };

    JavdbPlaylistsConfigController.prototype.describeSavedToken = function (saved) {
        if (!saved || !saved.hasToken) {
            return '当前没有保存登录态。';
        }

        var when = '';
        if (saved.obtainedUtc) {
            try {
                when = '，获取于 ' + new Date(saved.obtainedUtc).toLocaleString();
            } catch (e) {
                when = '';
            }
        }

        return '已有保存的登录态' + when + '。';
    };

    // 还没拉过图才拉：打开页面/切用户都会调它，重复拉等于白烧 captcha_key。
    JavdbPlaylistsConfigController.prototype.ensureJavdbCaptcha = function (scope) {
        if (this.captchaLoaded[scope]) {
            return;
        }

        this.captchaLoaded[scope] = true;
        this.loadJavdbCaptcha(scope);
    };

    JavdbPlaylistsConfigController.prototype.loadJavdbCaptcha = function (scope, keepMessage) {
        var self = this;
        var els = self.captchaElements(scope);
        if (!els.img) {
            return;
        }

        // 换图前先清掉旧 key：否则用户看着新图、提交的却是旧 key 对应的答案。
        self.captchaKeys[scope] = '';
        self.setCaptchaPlaceholder(els.img);
        if (els.input) {
            els.input.value = '';
        }

        var payload = self.captchaCredentials(scope);
        if (scope === 'admin') {
            // 管理节改的是全局配置，登录也要针对全局账号；带上 UserId 反而会解析到
            // 管理员自己那份 profile，token 落在别人用不到的键上。
            payload.UseGlobal = true;
        } else if (self.selectedUserId) {
            payload.UserId = self.selectedUserId;
        }

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/Captcha'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (data) {
            if (!data || !data.ok) {
                self.setJavdbLoginResult(scope, 'warn', (data && data.message) || '获取验证码失败。');
                return;
            }

            self.captchaKeys[scope] = data.key;
            els.img.classList.remove('jp-captcha-pending');
            els.img.src = data.image;

            // keepMessage=true 是登录失败后换图的场景：那条错误信息必须留在页面上，
            // 否则用户刚看到「验证码不对」就被「已有保存的登录态」覆盖掉。
            if (keepMessage) {
                return;
            }

            if (data.hint) {
                self.setJavdbLoginResult(scope, 'note', data.hint);
                return;
            }

            self.setJavdbLoginResult(scope, 'note', self.describeSavedToken(data.savedToken));
        }, function () {
            self.setJavdbLoginResult(scope, 'warn', '获取验证码失败，请检查 Emby 服务器到源站的网络。');
        });
    };

    JavdbPlaylistsConfigController.prototype.submitJavdbLogin = function (scope) {
        var self = this;
        var els = self.captchaElements(scope);
        var key = self.captchaKeys[scope];
        var word = els.input ? els.input.value.trim() : '';

        if (!key) {
            self.setJavdbLoginResult(scope, 'warn', '验证码未加载，请点击图片重试。');
            return;
        }

        if (!word) {
            self.setJavdbLoginResult(scope, 'warn', '请输入验证码。');
            return;
        }

        var payload = {
            CaptchaKey: key,
            Captcha: word
        };
        var creds = self.captchaCredentials(scope);
        if (creds.Username) {
            payload.Username = creds.Username;
        }
        if (creds.Password) {
            payload.Password = creds.Password;
        }
        if (scope === 'admin') {
            payload.UseGlobal = true;
        } else if (self.selectedUserId) {
            payload.UserId = self.selectedUserId;
        }

        Dashboard.showLoadingMsg();

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/Login'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (data) {
            Dashboard.hideLoadingMsg();

            if (data && data.ok) {
                // profileSaved=false：token 已落盘，但这份配置还没保存 ——
                // 定时任务读的是保存后的配置，必须用 warn 让用户看见后半句。
                self.setJavdbLoginResult(scope, data.profileSaved === false ? 'warn' : 'ok',
                    data.message || '登录成功，登录态已保存。');
                self.captchaKeys[scope] = '';
                if (els.input) {
                    els.input.value = '';
                }
                self.setCaptchaPlaceholder(els.img);

                return;
            }

            var message = (data && data.message) || '登录失败。';
            if (data && data.captchaFailed) {
                // 后端此时的消息是「驗證碼錯誤」的完整原文（带 action 后缀），
                // 对用户没有额外信息，直接换成能指导动作的短句。
                message = '验证码不正确，已换一张，请重新输入。';
            }

            self.setJavdbLoginResult(scope, 'warn', message);

            // key 已消耗：无论哪种失败都换图。密码错的场景换图当然也没用，
            // 但至少不会让用户对着一个已失效的 key 反复提交。
            self.loadJavdbCaptcha(scope, true);
        }, function () {
            Dashboard.hideLoadingMsg();
            self.setJavdbLoginResult(scope, 'warn', '登录请求失败，请查看 Emby 日志。');
            self.loadJavdbCaptcha(scope, true);
        });
    };

    // ── 测试登录 ────────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.testConnection = function () {
        var self = this;
        var result = self.$('testResult');
        if (result) {
            result.className = 'jp-note';
            result.textContent = '登录中，可能需要等待十几秒…';
        }

        Dashboard.showLoadingMsg();

        var payload = {};
        if (self.selectedUserId) {
            payload.UserId = self.selectedUserId;
        }

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/TestConnection'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (data) {
            Dashboard.hideLoadingMsg();
            if (result) {
                result.className = data.ok ? 'jp-ok' : 'jp-warn';
                result.textContent = data.message || (data.ok ? '成功' : '失败');
            }
        }, function () {
            Dashboard.hideLoadingMsg();
            if (result) {
                result.className = 'jp-warn';
                result.textContent = '请求失败，请查看 Emby 日志。';
            }
        });
    };

    // ── 自动更新 ────────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.loadUpdateStatus = function () {
        var self = this;
        var hint = self.$('updateHint');

        ApiClient.getJSON(ApiClient.getUrl('JavdbPlaylists/UpdateStatus')).then(function (status) {
            self.renderUpdateStatus(status, hint);
        }, function () {
            if (hint) {
                hint.textContent = '更新状态读取失败（插件可能尚未初始化）';
            }
        });
    };

    JavdbPlaylistsConfigController.prototype.renderUpdateStatus = function (status, hint) {
        var self = this;
        var box = self.$('updateResult');

        if (!status || !status.ok) {
            if (hint) {
                hint.textContent = (status && status.message) || '暂无更新信息';
            }
            return;
        }

        var parts = ['当前版本 ' + (status.currentVersion || '未知')];

        if (status.checkMode) {
            parts.push('检查方式 ' + status.checkMode);
        }

        if (status.latestVersion && status.latestVersion !== status.currentVersion) {
            parts.push('GitHub 最新 ' + status.latestVersion);
        }

        if (status.lastCheckUtc) {
            parts.push('上次检查 ' + self.formatDate(status.lastCheckUtc));
        }

        if (status.pendingRestart) {
            parts.push('⚠ 已下载 ' + (status.stagedVersion || '新版本') + '，重启 Emby 后生效');
        }

        // 插件 dll 路径：换文件依赖它。定位不到就直接把诊断摊在页面上（否则只看到一句「替换失败」）。
        if (status.pluginDllPath) {
            parts.push('插件文件 ' + status.pluginDllPath);
        } else {
            parts.push('⚠ 未定位到插件文件（自动更新无法换文件）');
        }

        if (hint) {
            hint.textContent = parts.join(' · ');
        }

        if (!box) {
            return;
        }

        var lines = [];

        if (status.lastStatus || status.lastMessage) {
            lines.push((status.lastStatus || '') + (status.lastMessage ? '：' + status.lastMessage : ''));
        }

        if (!status.pluginDllPath && status.pluginDllDiagnostics) {
            lines.push('');
            lines.push('插件 dll 定位诊断：');
            lines.push(status.pluginDllDiagnostics);
            box.className = 'jp-warn';
        } else {
            box.className = status.lastStatus === 'failed' ? 'jp-warn' : 'jp-note';
        }

        if (lines.length > 0) {
            box.textContent = lines.join('\n');
            box.style.whiteSpace = 'pre-wrap';
        }
    };

    JavdbPlaylistsConfigController.prototype.checkUpdate = function () {
        var self = this;
        var box = self.$('updateResult');

        if (box) {
            box.className = 'jp-note';
            box.textContent = '检查中（要访问 GitHub，可能需要十几秒）…';
        }

        Dashboard.showLoadingMsg();

        // 只下载 + 换文件，不重启：这一下重启会把当前浏览器会话踢掉。
        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/CheckUpdate'),
            dataType: 'json'
        }).then(function (data) {
            Dashboard.hideLoadingMsg();
            if (box) {
                box.className = data.ok ? 'jp-ok' : 'jp-warn';
                box.textContent = data.message || (data.ok ? '已是最新版本' : '检查失败');
            }
            self.loadUpdateStatus();
        }, function () {
            Dashboard.hideLoadingMsg();
            if (box) {
                box.className = 'jp-warn';
                box.textContent = '请求失败，请查看 Emby 日志。';
            }
        });
    };


    // ── 身份 / 多用户 ──────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.loadIdentity = function () {
        var self = this;
        var hint = self.$('profileEditorHint');
        if (hint) {
            hint.textContent = '读取中…';
        }

        Dashboard.showLoadingMsg();

        ApiClient.getJSON(ApiClient.getUrl('JavdbPlaylists/Me')).then(function (me) {
            Dashboard.hideLoadingMsg();
            if (hint) {
                hint.textContent = '';
            }
            self.applyIdentity(me);
        }, function () {
            Dashboard.hideLoadingMsg();
            if (hint) {
                hint.className = 'jp-warn';
                hint.textContent = '读取身份失败：请确认插件已初始化并重新登录 Emby。';
            }
        });
    };

    JavdbPlaylistsConfigController.prototype.applyIdentity = function (me) {
        var self = this;
        self.me = me || {};

        var user = self.me.user || {};
        var isAdmin = !!user.isAdmin;

        // 管理员区块：普通用户直接隐藏（不是靠 CSS 权限，数据也不会返回）。
        Array.prototype.forEach.call(self.view.querySelectorAll('.jp-admin-only'), function (el) {
            el.classList.toggle('jp-hidden', !isAdmin);
        });

        var title = self.$('profileSectionTitle');
        if (title) {
            title.textContent = isAdmin ? '用户片单配置' : '我的片单配置';
        }

        self.users = self.me.users || [];
        self.profilesById = {};
        (self.me.profiles || []).forEach(function (p) {
            if (p && p.userId) {
                self.profilesById[p.userId] = p;
            }
        });

        if (isAdmin) {
            self.renderProfileUserSelect();
            self.renderProfileOverview();

            // 保留管理员当前正在编辑的那个用户：保存完某个用户的配置后会走一次 loadIdentity，
            // 若无条件 selectProfileUser(user.id)，编辑器会突然跳回管理员自己。
            var keep = self.selectedUserId;
            var stillExists = !!keep && self.users.some(function (u) {
                return String(u.userId).toLowerCase() === String(keep).toLowerCase();
            });
            self.selectProfileUser(stillExists ? keep : user.id);

            self.loadConfig();
            self.loadUpdateStatus();
        } else {
            self.selectedUserId = user.id;
            self.fillProfileEditor(self.me.profile, user);
            self.showMyVisibility(self.me.profile);
            self.loadStatus();
        }

        self.setProfileEditable(self.me.canEdit !== false);
    };

    /// <summary>管理员关闭自助配置后，普通用户只能看不能改。</summary>
    JavdbPlaylistsConfigController.prototype.setProfileEditable = function (editable) {
        var section = this.$('secProfile');
        if (!section) {
            return;
        }

        Array.prototype.forEach.call(
            section.querySelectorAll('input, select, textarea, button'),
            function (el) {
                // 管理员按钮/刷新不在此列（它们本身就在 jp-admin-only 里，普通用户看不到）。
                if (el.classList.contains('jp-admin-only') || el.closest('.jp-admin-only')) {
                    return;
                }
                el.disabled = !editable;
            });

        var hint = this.$('profileEditorHint');
        if (!editable && hint) {
            hint.className = 'jp-warn';
            hint.textContent = '管理员已关闭普通用户自助配置：当前仅可查看。';
        }
    };

    JavdbPlaylistsConfigController.prototype.visibilityLabel = function (value) {
        if (value === 'Public') {
            return '所有用户可见';
        }
        if (value === 'Shared') {
            return '共享给指定用户';
        }
        return '仅归属用户自己';
    };

    JavdbPlaylistsConfigController.prototype.renderProfileUserSelect = function () {
        var select = this.$('selProfileUser');
        if (!select) {
            return;
        }

        select.innerHTML = this.users.map(function (u) {
            var label = (u.userName || u.userId) +
                (u.isAdmin ? '（管理员）' : '') +
                (u.hasProfile ? '' : ' · 未配置') +
                (u.orphan ? ' · 用户已删除' : '');
            return '<option value="' + u.userId + '">' + this.escapeHtml(label) + '</option>';
        }, this).join('');
    };

    JavdbPlaylistsConfigController.prototype.renderProfileOverview = function () {
        var self = this;
        var box = self.$('profileOverview');
        if (!box) {
            return;
        }

        if (!self.users.length) {
            box.innerHTML = '<span class="jp-note">Emby 里还没有用户。</span>';
            return;
        }

        box.innerHTML = self.users.map(function (u) {
            return '<div class="jp-user-row" data-profile-user="' + u.userId + '" style="cursor:pointer;">' +
                '<span class="jp-user-name">' + self.escapeHtml(u.userName || u.userId) +
                (u.isAdmin ? '<span class="jp-note"> 管理员</span>' : '') + '</span>' +
                '<span class="jp-note">' + (u.enabled ? '启用' : '停用') + ' · ' +
                self.escapeHtml(self.visibilityLabel(u.visibility)) +
                (u.hasProfile ? '' : ' · 未配置') + '</span>' +
                '</div>';
        }).join('');

        Array.prototype.forEach.call(box.querySelectorAll('[data-profile-user]'), function (row) {
            row.addEventListener('click', function () {
                self.selectProfileUser(row.getAttribute('data-profile-user'));
            });
        });
    };

    JavdbPlaylistsConfigController.prototype.selectProfileUser = function (userId) {
        var self = this;
        if (!userId) {
            return;
        }

        self.selectedUserId = userId;

        var select = self.$('selProfileUser');
        if (select && select.value !== userId) {
            select.value = userId;
        }

        var user = null;
        for (var i = 0; i < self.users.length; i++) {
            if (self.users[i].userId === userId) {
                user = self.users[i];
                break;
            }
        }
        user = user || { userId: userId, userName: userId };

        // 换了编辑对象就重新拉图：提示里的「已有登录态」是按账号算的，
        // 沿用一个旧 key 会让用户以为当前账号已经授权过了。
        self.captchaLoaded.profile = false;
        self.captchaKeys.profile = '';

        self.fillProfileEditor(self.profilesById[userId], user);

        var hint = self.$('profileUserHint');
        if (hint) {
            hint.textContent = '正在编辑：' + (user.userName || userId);
        }

        if (self.me && self.me.user && self.me.user.isAdmin) {
            self.loadStatus(userId);
        }
    };

    JavdbPlaylistsConfigController.prototype.fillProfileEditor = function (profile, user) {
        var self = this;
        var isAdmin = !!(self.me && self.me.user && self.me.user.isAdmin);
        var defaults = {
            enabled: true,
            javdbUsername: '',
            playlistNameTemplate: '',
            visibility: (self.me && self.me.global && self.me.global.defaultVisibility) || 'Private',
            sharedUserIds: []
        };

        profile = profile || defaults;

        self.setChecked('chkProfileEnabled', profile.enabled !== false);
        self.setValue('txtProfileUsername', profile.javdbUsername || '');
        self.setValue('txtProfilePassword', '');
        self.setValue('txtProfileNameTemplate', profile.playlistNameTemplate || '');
        self.setValue('selProfileVisibility', profile.visibility || defaults.visibility);

        self.renderSharedUsers(profile.sharedUserIds || [], user ? user.userId : '');
        self.updateSharedUsersVisibility();

        var saveBtn = self.$('btnProfileSave');
        if (saveBtn) {
            var span = saveBtn.querySelector('span');
            if (span) {
                span.textContent = isAdmin ? '保存该用户配置' : '保存我的配置';
            }
        }

        var deleteBtn = self.$('btnProfileDelete');
        if (deleteBtn) {
            deleteBtn.classList.toggle('jp-hidden', !(isAdmin && profile && profile.userId && profile.userId === self.selectedUserId && profile.updatedUtc));
        }

        var hint = self.$('profileEditorHint');
        if (hint) {
            hint.className = 'jp-note';
            hint.textContent = profile.updatedUtc
                ? '上次保存：' + self.formatDate(profile.updatedUtc)
                : '尚未保存过配置（保存后会按这里的设置生成播放列表）。';
        }

        // 普通用户看不到管理节，他们的账号就在这一节 —— 图必须在这里也有。
        self.ensureJavdbCaptcha('profile');
    };

    JavdbPlaylistsConfigController.prototype.renderSharedUsers = function (selectedIds, excludeUserId) {
        var self = this;
        var box = self.$('profileSharedUserList');
        if (!box) {
            return;
        }

        var selected = {};
        (selectedIds || []).forEach(function (id) {
            selected[String(id).toLowerCase()] = true;
        });

        var others = self.users.filter(function (u) {
            return u.userId !== excludeUserId && !u.orphan;
        });

        if (!others.length) {
            box.innerHTML = '<span class="jp-note">没有其他用户可共享。</span>';
            return;
        }

        box.innerHTML = others.map(function (u) {
            var id = String(u.userId).toLowerCase();
            return '<label><input type="checkbox" is="emby-checkbox" value="' + u.userId + '"' +
                (selected[id] ? ' checked' : '') + ' />' +
                '<span>' + self.escapeHtml(u.userName || u.userId) + '</span></label>';
        }).join('');
    };

    JavdbPlaylistsConfigController.prototype.updateSharedUsersVisibility = function () {
        var row = this.$('profileSharedUsers');
        var select = this.$('selProfileVisibility');
        if (!row || !select) {
            return;
        }

        var isAdmin = !!(this.me && this.me.user && this.me.user.isAdmin);
        row.classList.toggle('jp-hidden', !isAdmin || select.value !== 'Shared');
    };

    JavdbPlaylistsConfigController.prototype.collectSharedUserIds = function () {
        var box = this.$('profileSharedUserList');
        if (!box) {
            return [];
        }

        return Array.prototype.slice.call(box.querySelectorAll('input[type="checkbox"]'))
            .filter(function (el) { return el.checked; })
            .map(function (el) { return el.value; });
    };

    JavdbPlaylistsConfigController.prototype.showMyVisibility = function (profile) {
        var note = this.$('myVisibilityNote');
        if (!note) {
            return;
        }

        var visibility = (profile && profile.visibility) ||
            (this.me && this.me.global && this.me.global.defaultVisibility) || 'Private';

        note.classList.remove('jp-hidden');
        note.textContent = '可见范围由管理员设置：' + this.visibilityLabel(visibility) +
            '。你可以修改自己的 JavDB 账号、开关和名称模板。';
    };

    JavdbPlaylistsConfigController.prototype.saveProfile = function () {
        var self = this;
        if (!self.me || !self.me.user) {
            return;
        }

        var isAdmin = !!self.me.user.isAdmin;
        var targetUserId = self.selectedUserId || self.me.user.id;

        var payload = {
            UserId: targetUserId,
            Enabled: self.isChecked('chkProfileEnabled'),
            JavdbUsername: self.getValue('txtProfileUsername').trim(),
            JavdbPassword: self.getValue('txtProfilePassword'),
            PlaylistNameTemplate: self.getValue('txtProfileNameTemplate').trim()
        };

        if (isAdmin) {
            payload.Visibility = self.getValue('selProfileVisibility');
            payload.SharedUserIds = self.collectSharedUserIds().join(',');
        }

        var hint = self.$('profileEditorHint');
        if (hint) {
            hint.className = 'jp-note';
            hint.textContent = '保存中…';
        }

        Dashboard.showLoadingMsg();

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/Profile'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (data) {
            Dashboard.hideLoadingMsg();
            if (hint) {
                hint.className = data && data.ok ? 'jp-ok' : 'jp-warn';
                hint.textContent = (data && data.message) || (data && data.ok ? '已保存。' : '保存失败。');
            }

            if (data && data.ok) {
                self.loadIdentity();
            }
        }, function () {
            Dashboard.hideLoadingMsg();
            if (hint) {
                hint.className = 'jp-warn';
                hint.textContent = '保存失败，请查看 Emby 日志。';
            }
        });
    };

    JavdbPlaylistsConfigController.prototype.deleteProfile = function () {
        var self = this;
        if (!self.selectedUserId) {
            return;
        }

        if (!window.confirm('确定删除这个用户的片单配置吗？已生成的播放列表不会被删除。')) {
            return;
        }

        Dashboard.showLoadingMsg();

        ApiClient.ajax({
            type: 'DELETE',
            url: ApiClient.getUrl('JavdbPlaylists/Profile') + '?UserId=' + encodeURIComponent(self.selectedUserId),
            dataType: 'json'
        }).then(function (data) {
            Dashboard.hideLoadingMsg();
            var hint = self.$('profileEditorHint');
            if (hint) {
                hint.className = data && data.ok ? 'jp-ok' : 'jp-warn';
                hint.textContent = (data && data.message) || '已删除。';
            }
            self.loadIdentity();
        }, function () {
            Dashboard.hideLoadingMsg();
            var hint = self.$('profileEditorHint');
            if (hint) {
                hint.className = 'jp-warn';
                hint.textContent = '删除失败，请查看 Emby 日志。';
            }
        });
    };

    // ── 生命周期 ────────────────────────────────────────────────────────
    //
    // 这里必须返回 function init(view)，不能返回带 onResume / onPause 的构造器。
    //
    // Emby 4.10 的 viewmanager.addMethodsToPluginControllerFactory 逻辑是：
    //     controllerFactory.prototype.onResume && controllerFactory.prototype.onPause
    //         ? 直接用你的控制器（不再包 BaseView）
    //         : 用 BaseView 包一层（onBeginResume / onResume / onPause 都是 BaseView 提供的）
    // 而显示链路是：
    //     (controller.onBeginResume(...) || Promise.resolve()).then(() => 移除 page-hidden)
    //
    // 也就是说：自己实现 onResume 和 onPause 等于声明「我是完整视图控制器」，
    // 于是 Emby 不再套 BaseView —— 而 onBeginResume 只存在于 BaseView，
    // 结果就是 `viewController.onBeginResume is not a function`，页面永远停在 page-hidden。
    //
    // 返回一个普通函数后，Emby 会自动用 BaseView 包装，onBeginResume 就由 BaseView 提供；
    // 数据加载改挂 viewshow 事件（CustomCssJS、JavScraper 等插件都是这个写法）。

    return function init(view) {
        try {
            var controller = new JavdbPlaylistsConfigController(view);

            view.addEventListener('viewshow', function () {
                controller.loadIdentity();
            });

            view.addEventListener('viewhide', function () {
                Dashboard.hideLoadingMsg();
            });
        } catch (e) {
            // 初始化抛异常会让 Emby 跳过 viewbeforeshow，视图永远停在 page-hidden（表现为「打不开」）。
            // 这里把异常吃掉并把错误写到页面上 —— 空白页无法排查，错误横幅可以。
            try {
                var banner = document.createElement('div');
                banner.className = 'jp-warn';
                banner.style.padding = '1em';
                banner.style.whiteSpace = 'pre-wrap';
                banner.textContent = '配置页脚本初始化失败：' + (e && e.message ? e.message : e);
                view.insertBefore(banner, view.firstChild);
            } catch (ignored) {
                // 连插入横幅都失败就只能放弃，至少控制台还有记录。
            }

            if (window.console && console.error) {
                console.error('[JavDB Playlists] 配置页初始化失败', e);
            }
        }
    };
});
