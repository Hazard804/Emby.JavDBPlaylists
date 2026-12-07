define([], function () {
    'use strict';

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
                self.saveConfig();
                return false;
            });
        }

        this._on('btnTestConnection', function () { self.testConnection(); });
        this._on('btnRefreshStatus', function () { self.loadStatus(); });
        this._on('btnCheckUpdate', function () { self.checkUpdate(); });
        this._on('btnLibraryAll', function () { self.setAllLibraries(true); });
        this._on('btnLibraryNone', function () { self.setAllLibraries(false); });
        this._on('btnLibraryReload', function () {
            self.loadLibraries(self.collectLibraryIds().join(','));
        });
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

            self.loadLibraries(config.SearchLibraryIds);
            self.loadUpdateStatus();
            Dashboard.hideLoadingMsg();
        }, function () {
            Dashboard.hideLoadingMsg();
        });
    };

    JavdbPlaylistsConfigController.prototype.saveConfig = function () {
        var self = this;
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

            // 媒体库列表没读到时不要覆盖，避免把已有范围清空。
            if (self.libraryListLoaded) {
                config.SearchLibraryIds = self.collectLibraryIds().join(',');
            }

            ApiClient.updatePluginConfiguration(self.pluginId, config).then(function (result) {
                Dashboard.processPluginConfigurationUpdateResult(result);
                self.loadStatus();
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

    JavdbPlaylistsConfigController.prototype.loadStatus = function () {
        var self = this;
        var hint = self.$('statusHint');
        if (hint) {
            hint.textContent = '读取中…';
        }

        ApiClient.getJSON(ApiClient.getUrl('JavdbPlaylists/Status')).then(function (status) {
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

        if (status.cooldown && status.cooldown.untilUtc) {
            parts.push('<div class="jp-warn">冷却中：' + self.escapeHtml(status.cooldown.reason || '') +
                '，预计 ' + self.formatDate(status.cooldown.untilUtc) + ' 恢复</div>');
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
            return '<tr>' +
                '<td>' + self.escapeHtml(p.listName || p.listId) +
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

    // ── 测试登录 ────────────────────────────────────────────────────────

    JavdbPlaylistsConfigController.prototype.testConnection = function () {
        var self = this;
        var result = self.$('testResult');
        if (result) {
            result.className = 'jp-note';
            result.textContent = '登录中，可能需要等待十几秒…';
        }

        Dashboard.showLoadingMsg();

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JavdbPlaylists/TestConnection'),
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

        if (status.latestVersion && status.latestVersion !== status.currentVersion) {
            parts.push('GitHub 最新 ' + status.latestVersion);
        }

        if (status.lastCheckUtc) {
            parts.push('上次检查 ' + self.formatDate(status.lastCheckUtc));
        }

        if (status.pendingRestart) {
            parts.push('⚠ 已下载 ' + (status.stagedVersion || '新版本') + '，重启 Emby 后生效');
        }

        if (hint) {
            hint.textContent = parts.join(' · ');
        }

        if (box && status.lastMessage) {
            box.className = status.lastStatus === 'failed' ? 'jp-warn' : 'jp-note';
            box.textContent = (status.lastStatus || '') + '：' + status.lastMessage;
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
        var controller = new JavdbPlaylistsConfigController(view);

        view.addEventListener('viewshow', function () {
            controller.loadConfig();
            controller.loadStatus();
        });

        view.addEventListener('viewhide', function () {
            Dashboard.hideLoadingMsg();
        });
    };
});
