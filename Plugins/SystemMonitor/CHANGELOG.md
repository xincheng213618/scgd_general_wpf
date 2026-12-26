# Changelog

Versioned release notes for the SystemMonitor plugin.

## [1.4.3.13] 2026.12.22

- 性能监控的标题、读数和辅助文字随主题切换颜色，改善浅色主题下的可读性。

## [1.4.3.12] 2026.12.01

- 在后台采集进程计数，减少刷新系统监控时的界面卡顿。

## [1.4.3.11] 2026.11.01

- 适配 ColorVision 1.4.17.86，请先升级主程序。

## [1.4.3.10] 2026.10.08

- 随 ColorVision 1.4.16.5 同步更新，请先升级主程序。

## [1.4.3.9] 2026.10.07

- 随 ColorVision 1.4.16.1 更新，适配新版图像处理组件；需要先升级主程序。

## [1.4.3.8] 2026.10.03

- 随 ColorVision 1.4.15.54 同步更新插件包。

## [1.4.3.7] 2026.10.02

- 随 ColorVision 1.4.15.51 同步更新插件包。

## [1.4.3.5] - 2026-08-12

### Changed
- Defer status-source and performance-counter initialization until a detail view or status-bar item is visible.
- Rebind the monitor and status provider to the current configuration after import or reload.

### Fixed
- Keep timer policy, status metadata, and imported visibility settings on the same configuration instance.

## [1.4.3.4] - 2026-07-29

### Changed
- Stop periodic monitoring while the detail view and all dynamic status-bar items are hidden.
- Initialize Windows performance counters lazily and read only the enabled CPU or RAM metrics.
- Resume monitoring immediately when the detail view opens or a dynamic status-bar item is enabled.

### Fixed
- Eliminate the persistent idle CPU usage caused by polling four performance counters every second when monitoring was not visible.

## [1.0.1] - 2025-10-10

### Added
- XML documentation for all public APIs
- Minimum update speed validation (100ms) to prevent excessive CPU usage
- Thread safety for performance counter access
- Proper null checks for performance counters
- Drive ready state validation before adding to list
- Detailed error logging for cache cleanup operations

### Fixed
- **Critical**: Resource leak - Timer is now properly disposed in Dispose() method
- **Critical**: Performance counters are now properly disposed to prevent memory leaks
- **Critical**: Empty catch blocks replaced with proper error handling and logging
- Thread safety issue when accessing performance counters from timer callback
- Removed all commented dead code (CPU/RAM monitoring now fully implemented)
- UpdateSpeed now validates minimum value to prevent system overload

### Changed
- Performance counter initialization now properly initializes counters with first call
- ClearCache method now provides detailed feedback on deleted file count
- SystemMonitorSetting properties now use SetProperty helper for consistency
- Improved exception handling throughout with specific error messages
- Enhanced code documentation and inline comments

### Technical Improvements
- Added `_isDisposed` flag to prevent operations after disposal
- Added `_perfCounterLock` for thread-safe counter access
- Performance counters are now nullable to support proper cleanup
- Timer callback checks disposal state before executing
- Drive info only includes ready drives

## [1.0.0] - 2025-01-01

### Added
- Initial release
- Real-time CPU monitoring
- RAM usage tracking
- Disk space monitoring
- System time display
- Status bar integration
- Cache cleanup functionality
- Multi-language support
- Configuration panel in settings

### Features
- Configurable update interval
- Customizable time format
- Toggle time/RAM display in status bar
- Multiple disk drive support
