#pragma once

namespace GlassCompat
{
    /// Опрос из цикла хоста платформы (раз в ~2 с):
    /// 1) при включённых CrashReportEnabled + CrashReportAutoGenerate отслеживает появление
    ///    новых минидампов и запускает GlassSettings.Native через rundll32 для записи отчёта в папку
    ///    пользователя и показа уведомления Windows;
    /// 2) при активном расписании UpdateCheckInterval (кроме Never) периодически запускает
    ///    тихую проверку обновлений (GlassSettings.exe --check-updates-silent) для продуктов,
    ///    чьи LastCheckUtc просрочены. WindowsNotificationsEnabled на саму проверку не влияет
    ///    и управляет только показом тостов внутри GlassSettings.
    void HostPollCrashAutoReport() noexcept;

    /// Финальный сброс перед остановкой хоста (включая автоостановку после серии крашей Explorer):
    /// немедленно отправляет в GlassSettings.Native все свежие необработанные дампы
    /// и освобождает межпроцессный мьютекс наблюдателя.
    void HostFlushCrashAutoReportOnStop() noexcept;
}
