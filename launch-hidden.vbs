' 无窗口启动（自启 / 脚本调用）
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
root = fso.GetParentFolderName(WScript.ScriptFullName)
sh.Run """" & root & "\launch.cmd""", 0, False
