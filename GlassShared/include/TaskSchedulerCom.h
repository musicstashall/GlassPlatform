#pragma once

#include <wil/com.h>

#include <Windows.h>

#include <string>

#include <taskschd.h>

namespace GlassShared
{
    /// Session COM for Schedule.Service (task planner COM API).
    class TaskSchedulerCom
    {
    public:
        TaskSchedulerCom() noexcept = default;
        ~TaskSchedulerCom() noexcept { Disconnect(); }

        TaskSchedulerCom(const TaskSchedulerCom&) = delete;
        TaskSchedulerCom& operator=(const TaskSchedulerCom&) = delete;
        TaskSchedulerCom(TaskSchedulerCom&&) = delete;
        TaskSchedulerCom& operator=(TaskSchedulerCom&&) = delete;

        [[nodiscard]] bool Connect() noexcept;

        void Disconnect() noexcept;

        [[nodiscard]] bool IsConnected() const noexcept { return m_service != nullptr; }

        [[nodiscard]] ITaskService* Service() const noexcept { return m_service.get(); }

        [[nodiscard]] bool GetRegisteredTask(
            const wchar_t* folderPath, const wchar_t* taskName,
            wil::com_ptr<IRegisteredTask>& outTask) noexcept;

        [[nodiscard]] bool TaskExists(const wchar_t* folderPath, const wchar_t* taskName) noexcept;

        [[nodiscard]] bool FindTaskByNameRecursive(
            const wchar_t* taskName,
            wil::com_ptr<IRegisteredTask>& outTask,
            std::wstring* outFullPath) noexcept;

        [[nodiscard]] static bool RunTask(IRegisteredTask* task) noexcept;

        [[nodiscard]] static bool StopTask(IRegisteredTask* task) noexcept;

        [[nodiscard]] static bool GetTaskSchedulerEnabled(IRegisteredTask* task, bool* enabledOut) noexcept;

        [[nodiscard]] bool DeleteTaskByFullPath(const wchar_t* fullTaskPath) noexcept;

        [[nodiscard]] bool DeleteTaskInRootFolder(const wchar_t* taskName) noexcept;

        /// <summary>Удалить подпапку корня планировщика (пусто / нет — false, без исключения).</summary>
        [[nodiscard]] bool DeleteRootSubfolder(const wchar_t* folderName) noexcept;

    private:
        wil::com_ptr<ITaskService> m_service{};

        [[nodiscard]] bool EnsureConnectedRootFolder(wil::com_ptr<ITaskFolder>& rootOut) noexcept;

        [[nodiscard]] static bool FindInFolder(
            ITaskFolder* folder,
            const wchar_t* targetName,
            wil::com_ptr<IRegisteredTask>& outTask,
            std::wstring* outFullPath) noexcept;
    };

    [[nodiscard]] bool RunSchtasksOnTask(const wchar_t* fullTaskPathOrName, const wchar_t* verbArgs) noexcept;

    /// Режим запуска задачи: флаг задачи + флаги триггеров (единая модель со службой).
    enum class TaskStartMode : int
    {
        Unknown = 0,   // задачи нет / определение прочитать не удалось
        Auto = 1,      // задача включена, есть включённые триггеры
        Manual = 2,    // задача включена, все триггеры выключены — только ручной запуск
        Disabled = 3,  // задача выключена — планировщик не запускает ни триггеры, ни Run
    };

    /// Режим существующей задачи (Unknown — определение прочитать не удалось).
    [[nodiscard]] TaskStartMode QueryTaskStartMode(IRegisteredTask* task) noexcept;

    /// Включить/выключить задачу и её триггеры.
    /// Disabled — IRegisteredTask::put_Enabled(FALSE); Auto/Manual — флаг задачи и флаги
    /// триггеров через RegisterTaskDefinition(TASK_UPDATE) с путём папки из IRegisteredTask::Path.
    [[nodiscard]] bool SetTaskStartMode(
        ITaskService* service, IRegisteredTask* task, TaskStartMode mode) noexcept;

    /// Поток UI GlassSettings: с него нельзя обходить дерево задач.
    void NoteSchedulerUiThread() noexcept;

    [[nodiscard]] bool IsSchedulerUiThread() noexcept;

}
