#pragma once

namespace GlassCompat
{
    /// Опрос из цикла хоста платформы (раз в ~2 с):
    /// 1) при включённых CrashReportEnabled + CrashReportAutoGenerate отслеживает появление
    ///    новых минидампов и запускает GlassSettings.Native через rundll32 для записи отчёта в папку
    ///    пользователя и показа уведомления Windows;
    /// 2) при активном расписании UpdateCheckInterval (кроме Never) периодически запускает
    ///    тихую проверку обновлений в GlassSettings.Native через rundll32
    ///    (GlassSettings_CheckUpdatesSilentRundll) — GlassSettings.exe хост не запускает.
    ///    Опрос обновлений не зависит от watcher-role: каждый хост проверяет свою
    ///    битность (общий билд Glass — только x64-хост), WindowsNotificationsEnabled
    ///    на саму проверку не влияет и управляет только показом тостов.
    void HostPollCrashAutoReport() noexcept;

    /// Финальный сброс перед остановкой хоста (включая автоостановку после серии крашей Explorer):
    /// немедленно отправляет в GlassSettings.Native все свежие необработанные дампы
    /// и освобождает межпроцессный мьютекс наблюдателя.
    void HostFlushCrashAutoReportOnStop() noexcept;
}
