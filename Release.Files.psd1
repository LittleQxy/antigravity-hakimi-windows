@{
    Sources = @(
        'Hakimi.cs','DesktopTools.cs','Controls.cs','ModelActions.cs','ChineseHints.cs','Appearance.cs','UsageCharts.cs'
    )
    Runtime = @(
        'Uninstall.ps1','Uninstall.cmd','Installer.Common.ps1','Maintenance.ps1','hakimi.ico',
        'localization/NOTICE.txt','localization/zh-CN.json',
        'plugin/cli-status.cjs','plugin/dashboard.html','plugin/data.cjs','plugin/mcp_config.json',
        'plugin/plugin.json','plugin/server.cjs','plugin/snapshot.cjs'
    )
    Installer = @(
        'VERSION','README.md','Install.cmd','Install.ps1','Build-Launcher.ps1','Release.Files.psd1'
    )
}
