#pragma once

namespace GlassCompat
{
    /// Опрос из цикла хоста платформы (раз в ~2 с):
    /// 1) при включённых CrashReportEnabled + CrashReportAutoGenerate отслеживает появление
    ///    новых минидампов и запускает GlassSettings.exe --auto-report для записи отчёта в папку
    ///    пользователя и показа уведомления Windows;
    /// 2) при включённых WindowsNotificationsEnabled и активном расписании UpdateCheckInterval
    ///    периодически запускает тихую проверку обновлений (GlassSettings.exe --check-updates-silent).
    void HostPollCrashAutoReport() noexcept;

    /// Финальный сброс перед остановкой хоста (включая автоостановку после серии крашей Explorer):
    /// немедленно отправляет в GlassSettings.exe --auto-report все свежие необработанные дампы
    /// и освобождает межпроцессный мьютекс наблюдателя.
    void HostFlushCrashAutoReportOnStop() noexcept;
}
