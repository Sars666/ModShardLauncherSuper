using System;
using System.Collections.Generic;

namespace MslWorkbench
{
    public enum UiLang
    {
        Zh = 0,
        En = 1,
        Ru = 2
    }

    public static class Loc
    {
        public static UiLang Current = UiLang.Zh;

        private static readonly Dictionary<string, string[]> Table = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            // Window & Header
            { "win_title", new[] { "MSL-Super 工作台", "MSL-Super Workbench", "MSL-Super Панель" } },
            { "brand_sub", new[] { "工作台", "Workbench", "Панель" } },
            { "fast_on", new[] { "  ·  .NET 10 极速引擎", "  ·  .NET 10 Turbo Engine", "  ·  .NET 10 Турбо" } },
            { "tab_workbench", new[] { "工作台", "Workbench", "Панель" } },
            { "tab_sources", new[] { "模组源码", "Mod Sources", "Исходники" } },
            { "tab_settings", new[] { "设置", "Settings", "Настройки" } },

            // IO Bar
            { "base_title", new[] { "当前底包（输入）", "Base Package (Input)", "Базовый файл (вход)" } },
            { "btn_choose_base", new[] { "选择底包...", "Choose Base...", "Выбрать базу..." } },
            { "btn_preload_base", new[] { "预加载底包", "Preload Base", "Предзагрузка" } },
            { "out_title", new[] { "输出位置（保存目标）", "Output Location (Target)", "Выходной файл (цель)" } },
            { "btn_choose_out", new[] { "更改位置...", "Change Path...", "Изменить..." } },
            { "btn_open_dir", new[] { "打开目录", "Open Folder", "Открыть папку" } },
            { "base_unselected", new[] { "未选择底包文件", "No base file selected", "Базовый файл не выбран" } },
            { "badge_unselected", new[] { "未选择", "Not Set", "Не выбран" } },
            { "badge_missing", new[] { "文件不存在", "Missing", "Не найден" } },
            { "badge_loaded", new[] { "已加载到内存", "Loaded in Memory", "Загружен в память" } },
            { "badge_loaded_warn", new[] { "已加载（非默认校验）", "Loaded (Custom Checksum)", "Загружен (нестанд. хэш)" } },
            { "badge_auto_load", new[] { "{0:0.0} MB · 执行时自动读取", "{0:0.0} MB · Auto-load on run", "{0:0.0} МБ · Загрузка при старте" } },
            { "badge_auto_load_datawin", new[] { "{0:0.0} MB · 建议改选 vanilla.win", "{0:0.0} MB · Prefer vanilla.win", "{0:0.0} МБ · Лучше vanilla.win" } },
            { "badge_auto_backup", new[] { "首次将自动备份为 vanilla.win", "Auto-backup to vanilla.win", "Автобэкап в vanilla.win" } },
            { "out_unset", new[] { "未指定输出位置", "No output path set", "Путь вывода не задан" } },
            { "badge_same_as_base", new[] { "禁止覆盖当前底包", "Cannot Overwrite Base", "Нельзя перезаписать базу" } },
            { "badge_replace", new[] { "将安全替换现有文件", "Will Replace Existing", "Безопасная замена файла" } },
            { "badge_new_file", new[] { "将生成新文件", "Will Create New File", "Будет создан новый файл" } },

            // Mod Library
            { "mods_title", new[] { "模组列表", "Mods", "Список модов" } },
            { "mods_count", new[] { "已选 {0} / {1} 个模组", "{0} / {1} selected", "Выбрано {0} / {1}" } },
            { "btn_select_all", new[] { "全选", "Select All", "Выбрать все" } },
            { "btn_clear", new[] { "清空", "Clear", "Очистить" } },
            { "btn_refresh", new[] { "刷新", "Refresh", "Обновить" } },
            { "search_placeholder", new[] { "按名称、作者或简介筛选模组...", "Filter mods by name, author, or description...", "Поиск по названию, автору или описанию..." } },
            { "author_prefix", new[] { "作者 ", "By ", "Автор: " } },
            { "game_prefix", new[] { "游戏 ", "Game ", "Игра " } },
            { "expand_open", new[] { "展开 ▾", "Expand ▾", "Подробнее ▾" } },
            { "expand_close", new[] { "收起 ▴", "Collapse ▴", "Свернуть ▴" } },
            { "build_msl", new[] { "构建 MSL ", "Built with MSL ", "Сборка MSL " } },
            { "mod_missing", new[] { "文件缺失", "Missing", "Нет файла" } },
            { "mod_pending", new[] { "等待中", "Pending", "Ожидание" } },
            { "mod_running", new[] { "应用中...", "Applying...", "Применяется..." } },
            { "mod_done", new[] { "已完成", "Done", "Готово" } },
            { "mod_done_sec", new[] { "已完成 ({0:0.00}s)", "Done ({0:0.00}s)", "Готово ({0:0.00}с)" } },
            { "mod_failed", new[] { "失败", "Failed", "Ошибка" } },
            { "mod_queued", new[] { "已加入队列", "Queued", "В очереди" } },
            { "mod_unselected", new[] { "未选择", "Not Selected", "Не выбран" } },

            // Queue
            { "queue_title", new[] { "应用顺序", "Apply Order", "Порядок применения" } },
            { "smart_sort", new[] { "智能排序", "Smart sort", "Автопорядок" } },
            { "smart_hint", new[] { "优先恢复上次成功顺序。遇到同一脚本冲突时，从干净底包换序重试一次。手动移动会关闭智能排序。", "Restore the last successful order. Retry once from a clean base if a failing script was edited earlier. Manual moves disable this.", "Восстановить успешный порядок. При конфликте скрипта повторить один раз с чистой базы. Ручная перестановка отключает режим." } },
            { "conflict_script", new[] { "疑似冲突：{0} 失败，{1} 先前修改过 {2}。", "Possible conflict: {0} failed after {1} modified {2}.", "Возможный конфликт: ошибка {0} после изменения {2} модом {1}." } },
            { "retry_order", new[] { "智能排序：将 {0} 移至 {1} 前，重新加载底包并重试一次。", "Smart sort: retrying once from a clean base with {0} before {1}.", "Повтор с чистой базы: {0} перед {1}." } },
            { "retry_failed", new[] { "两种顺序均失败，已保留原队列。首次失败：{0}", "Both orders failed. Original order retained. First failure: {0}", "Оба порядка не сработали. Сохранён исходный порядок. Первая ошибка: {0}" } },
            { "missing_probe", new[] { "{0} 已完成，曾查找 {1} 个不存在的脚本（最多列出 6 个）：{2}", "{0} finished after looking up {1} missing scripts (up to 6 shown): {2}", "{0} завершён. Не найдено скриптов: {1} (до 6): {2}" } },
            { "queue_count", new[] { "共 {0} 个（从上到下依次应用）", "{0} mod(s) (applied top to bottom)", "{0} мод(ов) (сверху вниз)" } },
            { "btn_up", new[] { "上移", "Up", "Вверх" } },
            { "btn_down", new[] { "下移", "Down", "Вниз" } },
            { "btn_remove", new[] { "移出", "Remove", "Убрать" } },

            // Execution & Progress
            { "cta_apply_save", new[] { "应用模组并保存", "Apply Mods & Save", "Применить и сохранить" } },
            { "cta_running", new[] { "正在应用模组并保存...", "Applying Mods & Saving...", "Применение и сохранение..." } },
            { "btn_cancel", new[] { "取消", "Cancel", "Отмена" } },
            { "pair_title", new[] { "检测到双向冲突", "Conflict in both orders", "Конфликт в обоих порядках" } },
            { "pair_body", new[] { "在当前队列中，{0} 和 {1} 交换顺序后仍然失败。选择一项将取消勾选该模组，保存选择并从底包重新打包。取消可保留原队列。", "Patching failed with {0} and {1} in both orders. Disabling a mod saves your selection and rebuilds from the base file. Cancel to keep the original queue.", "Сборка с {0} и {1} не удалась в обоих порядках. Отключение мода сохранит выбор и запустит сборку заново. Отмена сохранит исходную очередь." } },
            { "pair_disable", new[] { "禁用 {0} 并继续打包", "Disable {0} and rebuild", "Отключить {0} и пересобрать" } },
            { "pair_details", new[] { "查看两次失败详情", "View both errors", "Показать обе ошибки" } },
            { "pair_cancel", new[] { "取消打包", "Cancel patching", "Отменить сборку" } },
            { "pair_disabled", new[] { "已禁用 {0}，正在重新打包。", "Disabled {0}. Rebuilding from the base file.", "Мод {0} отключён. Повторная сборка." } },
            { "btn_cancelling", new[] { "正在取消...", "Cancelling...", "Отмена..." } },
            { "chk_force_cold", new[] { "强制冷重建（跳过缓存）", "Force Cold Rebuild (Skip Cache)", "Полная пересборка (без кэша)" } },
            { "chk_force_cold_desc", new[] {
                "开启后，每次点击「应用模组并保存」都将跳过磁盘中的 L3 成品缓存、原版索引缓存 (.vidx) 与贴图图集缓存 (.mtex)，从零重新执行全部模组补丁并刷新缓存。日常使用建议保持关闭以获得极速打包体验；仅在更新了游戏本体、修改了同名 .sml 模组或怀疑缓存异常时开启一次。",
                "When enabled, clicking \"Apply Mods & Save\" skips disk L3 build cache, vanilla index cache (.vidx), and texture atlas cache (.mtex), rebuilding all mods from scratch and refreshing caches. Keep this off for daily use for maximum speed; enable it once after a game update, editing an .sml mod, or troubleshooting cache issues.",
                "При включении нажатие «Применить и сохранить» игнорирует дисковый кэш сборки L3, индекс базы (.vidx) и кэш текстур (.mtex), полностью пересобирая все моды с нуля и обновляя кэш. Для обычного использования оставьте выключенным; включайте разово после обновления игры или правки .sml."
            } },
            { "step_0", new[] { "1. 底包", "1. Base", "1. База" } },
            { "step_1", new[] { "2. 准备", "2. Prep", "2. Подг." } },
            { "step_2", new[] { "3. 应用模组", "3. Patch Mods", "3. Моды" } },
            { "step_3", new[] { "4. 校验完成", "4. Validated", "4. Проверено" } },
            { "step_4", new[] { "5. 写出成功", "5. Saved", "5. Записано" } },
            { "metric_stage", new[] { "当前阶段", "Current Stage", "Текущий этап" } },
            { "metric_mod", new[] { "正在处理模组", "Active Mod", "Текущий мод" } },
            { "metric_done", new[] { "已完成数量", "Completed", "Завершено" } },
            { "metric_elapsed", new[] { "已用时间", "Elapsed", "Время" } },
            { "stage_idle", new[] { "待命", "Idle", "Ожидание" } },
            { "stage_starting", new[] { "正在启动", "Starting", "Запуск" } },
            { "stage_loading_base", new[] { "正在读取底包", "Loading Base File", "Чтение базы" } },
            { "stage_base_ready", new[] { "底包已就绪", "Base Ready", "База готова" } },
            { "stage_base_failed", new[] { "底包读取失败", "Base Load Failed", "Ошибка чтения базы" } },
            { "stage_preparing", new[] { "正在准备补丁环境", "Preparing Environment", "Подготовка среды" } },
            { "stage_prewarming", new[] { "正在预热索引缓存", "Loading Index Cache", "Загрузка индекса" } },
            { "stage_patching", new[] { "正在应用模组", "Applying Mods", "Применение модов" } },
            { "stage_finalizing", new[] { "正在收尾并校验完整性", "Finalizing & Validating", "Завершение и проверка" } },
            { "stage_validating", new[] { "完整性自检", "Integrity Validation", "Проверка целостности" } },
            { "stage_patched", new[] { "补丁与校验完成，准备写出", "Patched & Validated, Saving", "Патч проверен, запись" } },
            { "stage_writing", new[] { "正在写出并验证输出文件", "Writing & Verifying Output", "Запись и проверка файла" } },
            { "stage_saving_loot", new[] { "正在保存战利品表", "Saving Loot Tables", "Сохранение таблиц лута" } },
            { "stage_saved", new[] { "文件写出成功", "File Saved", "Файл записан" } },
            { "stage_cancelled", new[] { "已取消", "Cancelled", "Отменено" } },
            { "stage_failed_patch", new[] { "补丁阶段失败", "Patch Failed", "Ошибка патча" } },
            { "stage_failed_write", new[] { "补丁已完成，但文件写出失败", "Patched, But File Write Failed", "Патч готов, но запись не удалась" } },
            { "stage_backup_vanilla", new[] { "正在校验并备份原版底包", "Verifying & Backing Up Vanilla", "Проверка и бэкап vanilla" } },
            { "detail_idle", new[] { "选择底包、勾选模组并确认输出位置后，点击「应用模组并保存」。", "Select base file, mods, and output path, then click \"Apply Mods & Save\".", "Выберите базу, моды и путь вывода, затем нажмите «Применить и сохранить»." } },
            { "detail_starting", new[] { "准备后台执行补丁流程...", "Preparing background patch pipeline...", "Подготовка фонового патча..." } },
            { "detail_base_ready", new[] { "底包已读取到内存，可直接点击「应用模组并保存」。", "Base loaded into memory. Click \"Apply Mods & Save\" to proceed.", "База загружена в память. Нажмите «Применить и сохранить»." } },
            { "detail_cancelling", new[] { "已请求取消，将在当前步骤安全结束后停止（不会改动输出文件）...", "Cancellation requested. Stopping safely after current step (output untouched)...", "Запрошена отмена. Безопасная остановка после текущего шага..." } },
            { "detail_cancelled", new[] { "已在「{0}」阶段安全取消，未改动输出文件。", "Safely cancelled during \"{0}\"; output file untouched.", "Безопасно отменено на этапе «{0}»; файл не изменён." } },
            { "detail_done_summary", new[] { "补丁耗时 {0:0.00}s，写出耗时 {1:0.00}s，总计 {2}", "Patch {0:0.00}s, write {1:0.00}s, total {2}", "Патч {0:0.00}с, запись {1:0.00}с, всего {2}" } },
            { "detail_saved_mb", new[] { "已写出 {0} ({1:0.00} MB)", "Wrote {0} ({1:0.00} MB)", "Записано {0} ({1:0.00} МБ)" } },

            // Validation & Safety Errors
            { "val_no_base", new[] { "请先选择有效的游戏底包（如 data.win 或 vanilla.win）。", "Please select a valid base file (e.g. data.win or vanilla.win).", "Выберите базовый файл (например, data.win или vanilla.win)." } },
            { "val_no_out", new[] { "请先指定输出位置。", "Please specify an output path.", "Укажите путь для сохранения." } },
            { "val_same_path", new[] { "输出位置不能覆盖当前底包；若已有 vanilla.win，请先将底包切换为 vanilla.win。", "Output cannot overwrite the base file; if vanilla.win exists, select vanilla.win as base.", "Нельзя перезаписать базу; если есть vanilla.win, выберите его как базу." } },
            { "val_bad_path", new[] { "底包或输出路径格式无效。", "Invalid base or output path.", "Некорректный путь базы или вывода." } },
            { "val_no_mods", new[] { "请至少勾选 1 个要应用的模组。", "Select at least 1 mod to apply.", "Выберите хотя бы 1 мод для применения." } },
            { "err_vanilla_already_patched", new[] { "检测到当前 data.win 已包含 MSL 补丁标记（{0}），禁止自动备份为 vanilla.win！\n请先在 Steam 中「验证游戏文件的完整性」还原干净原版 data.win 后重试。", "Detected existing MSL patch markers ({0}) in data.win. Refusing to back up a patched file as vanilla.win!\nPlease verify game file integrity in Steam first to restore a clean data.win.", "Обнаружены следы патча MSL ({0}) в data.win. Автобэкап в vanilla.win заблокирован!\nПроверьте целостность файлов в Steam для восстановления оригинала." } },
            { "err_game_running", new[] { "检测到 Stoneshard 游戏进程正在运行，可能锁定 data.win 导致写入失败。请先关闭游戏后重试。", "Stoneshard is currently running and may lock data.win. Please close the game first and retry.", "Игра Stoneshard запущена и может блокировать data.win. Закройте игру и повторите." } },
            { "err_disk_space", new[] { "目标磁盘可用空间不足：需要约 {0:0} MB，当前仅剩 {1:0} MB。", "Insufficient disk space on target drive: need ~{0:0} MB, only {1:0} MB free.", "Недостаточно места на диске: требуется ~{0:0} МБ, доступно {1:0} МБ." } },
            { "close_busy_title", new[] { "任务仍在运行", "Task Still Running", "Задача выполняется" } },
            { "close_busy_body", new[] { "当前正在执行补丁或文件写出操作。现在关闭将立即发送取消信号并中止任务，确定要关闭窗口吗？", "A patch or file write is currently running. Closing will cancel and abort the task. Close anyway?", "Идёт применение патча или запись файла. Закрытие отменит задачу. Закрыть?" } },

            // Banners
            { "banner_ok_title", new[] { "补丁完成，且文件写出与完整性校验通过", "Patch Complete, Validated & Saved", "Патч применён, проверен и записан" } },
            { "banner_ok_body", new[] { "已应用 {0} 个模组（补丁 {1:0.00}s，写出 {2:0.00}s，总计 {5:0.00}s）。\n输出文件：{3}（{4:0.00} MB）", "Applied {0} mod(s) (patch {1:0.00}s, write {2:0.00}s, total {5:0.00}s).\nOutput: {3} ({4:0.00} MB)", "Применено модов: {0} (патч {1:0.00}с, запись {2:0.00}с, всего {5:0.00}с).\nФайл: {3} ({4:0.00} МБ)" } },
            { "banner_open_out", new[] { "打开输出目录", "Open Output Folder", "Открыть папку вывода" } },
            { "banner_cancel_title", new[] { "操作已取消（未改动输出文件）", "Cancelled (Output File Untouched)", "Отменено (выходной файл не изменён)" } },
            { "banner_cancel_body", new[] { "停止阶段：{0}   |   已完成模组：{1} / {2}   |   已用时间：{3}\n下次点击「应用模组并保存」时将自动使用干净底包。", "Stopped at: {0}   |   Completed: {1} / {2}   |   Elapsed: {3}\nThe next run will automatically use a clean base file.", "Остановлено на: {0}   |   Готово: {1} / {2}   |   Время: {3}\nСледующий запуск автоматически использует чистую базу." } },
            { "banner_fail_patch", new[] { "补丁阶段失败（未改动输出文件）", "Patch Failed (Output File Untouched)", "Ошибка патча (выходной файл не изменён)" } },
            { "banner_fail_write", new[] { "补丁已完成，但文件写出或校验失败（原文件未损）", "Patched, But Write/Validation Failed (Target Safe)", "Патч готов, но запись/проверка не удалась" } },
            { "banner_fail_body", new[] { "失败步骤：{0}   |   涉及模组：{1}\n错误原因：{2}\n日志文件：{3}", "Stage: {0}   |   Mod: {1}\nReason: {2}\nLog file: {3}", "Этап: {0}   |   Мод: {1}\nПричина: {2}\nФайл лога: {3}" } },
            { "no_specific_mod", new[] { "无特定模组", "None", "Нет" } },
            { "btn_view_full_log", new[] { "查看完整日志", "View Full Log", "Полный лог" } },
            { "btn_copy_error", new[] { "复制错误信息", "Copy Error", "Копировать ошибку" } },
            { "btn_open_logs", new[] { "打开日志文件夹", "Open Logs Folder", "Папка логов" } },

            // Log Drawer
            { "log_title", new[] { "运行日志", "Activity Log", "Журнал работы" } },
            { "log_summary", new[] { "简洁摘要", "Summary", "Кратко" } },
            { "log_full", new[] { "完整日志", "Full Log", "Полный лог" } },
            { "btn_copy_log", new[] { "复制当前内容", "Copy Current View", "Копировать" } },
            { "log_copied_summary", new[] { "已复制简洁日志摘要。", "Copied log summary.", "Краткий журнал скопирован." } },
            { "log_copied_full", new[] { "已复制完整日志视图内容。", "Copied full log view.", "Полный журнал скопирован." } },
            { "log_disk_hint", new[] { "{0}  ·  {1:0.#} KB（完整日志保留在磁盘）", "{0}  ·  {1:0.#} KB (full log saved on disk)", "{0}  ·  {1:0.#} КБ (полный лог на диске)" } },
            { "log_wait_dir", new[] { "等待启动器创建日志目录。", "Waiting for log directory...", "Ожидание папки логов..." } },
            { "log_wait_file", new[] { "等待启动器写入日志。", "Waiting for log file...", "Ожидание файла лога..." } },
            { "log_busy_retry", new[] { "日志文件正在写入，稍后自动刷新...", "Log file busy, retrying...", "Файл лога занят, повтор..." } },
            { "log_access_denied", new[] { "日志文件暂时无法访问。", "Log file temporarily inaccessible.", "Нет доступа к файлу лога." } },
            { "log_truncated_banner", new[] { "[提示：界面仅预览最近 2 MB，完整原始日志已原样保留在磁盘：{0}]", "[Note: UI previews the last 2 MB; full log is on disk: {0}]", "[Показаны последние 2 МБ; полный лог на диске: {0}]" } },

            // Mod Sources Tab
            { "src_title", new[] { "模组源码（ModSources）", "Mod Sources (ModSources)", "Исходники модов (ModSources)" } },
            { "src_count", new[] { "共发现 {0} 个源码项目", "{0} source project(s) found", "Найдено проектов: {0}" } },
            { "src_dir_label", new[] { "源码目录：", "Sources folder: ", "Папка исходников: " } },
            { "src_hint", new[] { "将模组源码文件夹放入 ModSources 目录后，可在此直接编译打包为 .sml。", "Place mod source folders into ModSources to compile and pack them into .sml files.", "Поместите папки с исходниками в ModSources для сборки в .sml." } },
            { "btn_refresh_src", new[] { "刷新源码列表", "Refresh Sources", "Обновить список" } },
            { "btn_open_src_dir", new[] { "打开 ModSources 文件夹", "Open ModSources Folder", "Открыть ModSources" } },
            { "btn_open_mods_dir", new[] { "打开 Mods 文件夹", "Open Mods Folder", "Открыть Mods" } },
            { "src_empty_title", new[] { "ModSources 目录当前为空", "ModSources Folder Is Empty", "Папка ModSources пуста" } },
            { "src_empty_body", new[] { "如果你只需要使用现成的 .sml 模组，直接返回「工作台」勾选并点击「应用模组并保存」即可。\n如需从源码编译模组，请将包含 .cs 源码的模组目录放入 ModSources 文件夹后点「刷新源码列表」。", "If you only use pre-built .sml mods, return to Workbench, select mods, and click \"Apply Mods & Save\".\nTo compile from source, place mod folders containing .cs files into ModSources and click Refresh.", "Если вы используете готовые .sml моды, вернитесь в «Панель».\nДля сборки из исходников поместите папки с .cs в ModSources и нажмите «Обновить список»." } },
            { "btn_pack_sml", new[] { "编译打包 (.sml)", "Build & Pack (.sml)", "Собрать (.sml)" } },
            { "src_packing", new[] { "正在后台编译打包 {0}...", "Building & packing {0}...", "Сборка {0}..." } },
            { "src_pack_ok", new[] { "已成功编译打包 {0}，并刷新了工作台模组列表。", "Successfully packed {0} and refreshed mods.", "Успешно собрано {0}, список обновлён." } },
            { "src_pack_fail", new[] { "编译打包 {0} 未成功，请返回工作台查看日志。", "Packing {0} failed; check workbench logs.", "Сборка {0} не удалась; см. журнал." } },

            // Settings Tab
            { "set_general_title", new[] { "常规与语言设置", "General & Language", "Общие и язык" } },
            { "set_lang_label", new[] { "界面与 MSL 语言：", "UI & MSL Language:", "Язык интерфейса:" } },
            { "set_lang_saved", new[] { "已切换语言并保存到 Settings.json。", "Language updated and saved to Settings.json.", "Язык обновлён и сохранён в Settings.json." } },
            { "set_log_mode", new[] { "日志模式：已采用无黑框图形启动（Windows GUI），完整日志自动持续写入 logs 目录并在工作台底部实时展示。", "Logging: Running in console-free GUI mode. Full logs are continuously written to logs/ and shown live in the workbench.", "Логи: запуск без консольного окна (GUI). Полный журнал пишется в папку logs и отображается внизу." } },
            { "set_paths_title", new[] { "路径与目录快捷入口", "Paths & Quick Folders", "Пути и быстрые папки" } },
            { "set_base_prefix", new[] { "当前底包：", "Base file: ", "Базовый файл: " } },
            { "set_out_prefix", new[] { "输出位置：", "Output path: ", "Путь вывода: " } },
            { "btn_open_launcher_dir", new[] { "打开启动器目录", "Open Launcher Folder", "Папка лаунчера" } },
            { "btn_reset_out", new[] { "重置默认输出位置", "Reset Default Output Path", "Сбросить путь вывода" } },
            { "set_reset_done", new[] { "已将输出位置重置为默认路径。", "Output path reset to default.", "Путь вывода сброшен по умолчанию." } },
            { "set_engine_title", new[] { "引擎与配置文件信息", "Engine & Config Info", "Движок и конфигурация" } },
            { "set_engine_line", new[] { "MSL 版本：{0}    |    UTMT 版本：{1}    |    运行时：.NET {2}", "MSL: {0}    |    UTMT: {1}    |    Runtime: .NET {2}", "MSL: {0}    |    UTMT: {1}    |    Среда: .NET {2}" } },
            { "enabled_yes", new[] { "已启用", "Enabled", "Включён" } },
            { "enabled_no", new[] { "未检测到", "Not Detected", "Не обнаружен" } },
            { "set_cfg_prefix", new[] { "工作台配置：", "Workbench config: ", "Конфиг панели: " } },

            // Game Version, Branch & Launch
            { "game_ver_branch", new[] { "游戏 v{0} · 测试分支: {1}", "Game v{0} · Branch: {1}", "Игра v{0} · Ветка: {1}" } },
            { "game_ver_stable", new[] { "游戏 v{0} · 正式版", "Game v{0} · Stable", "Игра v{0} · Стабильная" } },
            { "game_branch_only", new[] { "测试分支: {0}", "Branch: {0}", "Ветка: {0}" } },
            { "mod_ver_mismatch", new[] { "⚠ 目标版本 {0} (当前 {1})", "⚠ Target {0} (Game {1})", "⚠ Цель {0} (Игра {1})" } },
            { "btn_launch_game", new[] { "开始游戏", "Launch Game", "Запуск игры" } },
            { "launch_title", new[] { "启动 Stoneshard", "Launch Stoneshard", "Запуск Stoneshard" } },
            { "launch_already_running", new[] { "检测到 StoneShard.exe 已经在运行中。", "StoneShard.exe is already running.", "StoneShard.exe уже запущен." } },
            { "launch_not_found", new[] { "未在游戏目录找到 StoneShard.exe，请检查输出位置或手动从 Steam 启动。", "StoneShard.exe was not found in the game folder.", "StoneShard.exe не найден в папке игры." } },
            { "launch_unsaved_prompt", new[] { "当前有未保存的模组更改，是否先「应用模组并保存」再启动游戏？\n\n• 是：先保存再自动启动游戏\n• 否：直接启动当前游戏（不含本次未保存更改）\n• 取消：留在工作台", "You have unsaved mod changes. Apply & save before launching?\n\n• Yes: Save first, then launch\n• No: Launch current game as-is\n• Cancel: Stay in workbench", "Есть несохранённые изменения модов. Сохранить перед запуском?\n\n• Да: сначала сохранить, затем запустить\n• Нет: запустить текущую версию\n• Отмена: остаться в лаунчере" } }
        };

        public static UiLang FromSettingString(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return UiLang.Zh;
            var v = value.Trim();
            if (string.Equals(v, "English", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "en", StringComparison.OrdinalIgnoreCase))
                return UiLang.En;
            if (string.Equals(v, "Russian", StringComparison.OrdinalIgnoreCase) || v == "Русский" || string.Equals(v, "ru", StringComparison.OrdinalIgnoreCase))
                return UiLang.Ru;
            return UiLang.Zh;
        }

        public static string Get(string key)
        {
            if (!Table.TryGetValue(key, out var arr) || arr == null || arr.Length == 0) return key;
            int idx = (int)Current;
            if (idx < 0 || idx >= arr.Length) idx = 0;
            return arr[idx];
        }

        public static string Fmt(string key, params object[] args)
        {
            return string.Format(Get(key), args);
        }
    }
}
