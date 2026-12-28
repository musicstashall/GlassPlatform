#pragma once

// GlassSync: Win32-примитивы синхронизации для кода, который живёт внутри
// чужих процессов (GlassCompat/GlassCore/WndCompat/ExplorerCompat/
// TaskbarCompat/UICompat и влинкованная в них GlassShared).
//
// Почему не std::mutex/std::condition_variable/std::call_once: эти типы
// реализованы в msvcp140.dll, которую загрузчик подвязывает ПО ИМЕНИ —
// если процесс приложения уже загрузил свою (часто старую) копию CRT из
// каталога приложения, раскладка internal-состояния STL-объектов,
// зашитая в наши заголовки при сборке, расходится с ожиданиями старой
// библиотеки (полевое падение CapCut: mtx_do_lock читает нулевой
// указатель внутреннего состояния).
//
// SRWLOCK/CONDITION_VARIABLE/INIT_ONCE реализованы ОС (kernelbase),
// имеют нулевую валидную инициализацию и не требуют CRT вообще:
// объект работает даже если динамическая инициализация статики не
// выполнялась (ранние колбэки хуков, loader lock, reload-циклы DLL).
// Все операции noexcept: Win32-вызовы не бросают C++-исключений,
// что важно для кода в SEH-регионах и noexcept-обработчиках.

#include <windows.h>

#include <chrono>
#include <exception>
#include <type_traits>
#include <utility>

// ── Exclusive mutex на SRWLOCK ─────────────────────────────────────────────
class GlassMutex
{
public:
    GlassMutex() noexcept = default;
    GlassMutex(const GlassMutex&) = delete;
    GlassMutex& operator=(const GlassMutex&) = delete;
    GlassMutex(GlassMutex&&) = delete;
    GlassMutex& operator=(GlassMutex&&) = delete;

    void lock() noexcept { AcquireSRWLockExclusive(&lock_); }
    void unlock() noexcept { ReleaseSRWLockExclusive(&lock_); }
    [[nodiscard]] bool try_lock() noexcept
    {
        return TryAcquireSRWLockExclusive(&lock_) != FALSE;
    }

    [[nodiscard]] SRWLOCK* native_handle() noexcept { return &lock_; }
    [[nodiscard]] const SRWLOCK* native_handle() const noexcept { return &lock_; }

private:
    SRWLOCK lock_ = SRWLOCK_INIT;
};

// ── Read/write mutex на SRWLOCK (shared readers / exclusive writer) ───────
class GlassRWMutex
{
public:
    GlassRWMutex() noexcept = default;
    GlassRWMutex(const GlassRWMutex&) = delete;
    GlassRWMutex& operator=(const GlassRWMutex&) = delete;
    GlassRWMutex(GlassRWMutex&&) = delete;
    GlassRWMutex& operator=(GlassRWMutex&&) = delete;

    void lock() noexcept { AcquireSRWLockExclusive(&lock_); }
    void unlock() noexcept { ReleaseSRWLockExclusive(&lock_); }
    [[nodiscard]] bool try_lock() noexcept
    {
        return TryAcquireSRWLockExclusive(&lock_) != FALSE;
    }

    void lock_shared() noexcept { AcquireSRWLockShared(&lock_); }
    void unlock_shared() noexcept { ReleaseSRWLockShared(&lock_); }
    [[nodiscard]] bool try_lock_shared() noexcept
    {
        return TryAcquireSRWLockShared(&lock_) != FALSE;
    }

    [[nodiscard]] SRWLOCK* native_handle() noexcept { return &lock_; }
    [[nodiscard]] const SRWLOCK* native_handle() const noexcept { return &lock_; }

private:
    SRWLOCK lock_ = SRWLOCK_INIT;
};

// ── RAII-захваты (аналоги std::lock_guard / unique_lock / shared_lock) ─────
template <class Mutex>
class GlassLockGuard
{
public:
    explicit GlassLockGuard(Mutex& mutex) noexcept
        : mutex_(&mutex)
    {
        mutex_->lock();
    }

    ~GlassLockGuard() { mutex_->unlock(); }

    GlassLockGuard(const GlassLockGuard&) = delete;
    GlassLockGuard& operator=(const GlassLockGuard&) = delete;
    GlassLockGuard(GlassLockGuard&&) = delete;
    GlassLockGuard& operator=(GlassLockGuard&&) = delete;

private:
    Mutex* mutex_;
};

template <class Mutex>
class GlassUniqueLock
{
public:
    GlassUniqueLock() noexcept = default;

    explicit GlassUniqueLock(Mutex& mutex)
        : mutex_(&mutex)
    {
        lock();
    }

    ~GlassUniqueLock() { unlock(); }

    GlassUniqueLock(const GlassUniqueLock&) = delete;
    GlassUniqueLock& operator=(const GlassUniqueLock&) = delete;

    GlassUniqueLock(GlassUniqueLock&& other) noexcept
        : mutex_(std::exchange(other.mutex_, nullptr))
        , owns_(std::exchange(other.owns_, false))
    {
    }

    GlassUniqueLock& operator=(GlassUniqueLock&& other) noexcept
    {
        if (this != &other)
        {
            unlock();
            mutex_ = std::exchange(other.mutex_, nullptr);
            owns_ = std::exchange(other.owns_, false);
        }
        return *this;
    }

    void lock()
    {
        if (mutex_ && !owns_)
        {
            mutex_->lock();
            owns_ = true;
        }
    }

    void unlock() noexcept
    {
        if (mutex_ && owns_)
        {
            mutex_->unlock();
            owns_ = false;
        }
    }

    [[nodiscard]] bool owns_lock() const noexcept { return owns_; }
    [[nodiscard]] explicit operator bool() const noexcept { return owns_; }
    [[nodiscard]] Mutex* mutex() const noexcept { return mutex_; }
    [[nodiscard]] SRWLOCK* native_handle() const noexcept
    {
        return mutex_ ? mutex_->native_handle() : nullptr;
    }

private:
    Mutex* mutex_ = nullptr;
    bool owns_ = false;
};

template <class Mutex>
class GlassSharedLock
{
public:
    GlassSharedLock() noexcept = default;

    explicit GlassSharedLock(Mutex& mutex)
        : mutex_(&mutex)
    {
        lock_shared();
    }

    ~GlassSharedLock() { unlock_shared(); }

    GlassSharedLock(const GlassSharedLock&) = delete;
    GlassSharedLock& operator=(const GlassSharedLock&) = delete;

    GlassSharedLock(GlassSharedLock&& other) noexcept
        : mutex_(std::exchange(other.mutex_, nullptr))
        , owns_(std::exchange(other.owns_, false))
    {
    }

    GlassSharedLock& operator=(GlassSharedLock&& other) noexcept
    {
        if (this != &other)
        {
            unlock_shared();
            mutex_ = std::exchange(other.mutex_, nullptr);
            owns_ = std::exchange(other.owns_, false);
        }
        return *this;
    }

    // Имена lock()/unlock() — как у std::shared_lock (это shared-захват).
    void lock()
    {
        if (mutex_ && !owns_)
        {
            mutex_->lock_shared();
            owns_ = true;
        }
    }

    void lock_shared() { lock(); }

    void unlock() noexcept
    {
        if (mutex_ && owns_)
        {
            mutex_->unlock_shared();
            owns_ = false;
        }
    }

    void unlock_shared() noexcept { unlock(); }

    [[nodiscard]] bool owns_lock() const noexcept { return owns_; }
    [[nodiscard]] explicit operator bool() const noexcept { return owns_; }
    [[nodiscard]] Mutex* mutex() const noexcept { return mutex_; }

private:
    Mutex* mutex_ = nullptr;
    bool owns_ = false;
};

// ── Condition variable на Win32 CONDITION_VARIABLE ─────────────────────────
// Работает в паре с GlassUniqueLock<GlassMutex>: SleepConditionVariableSRW
// атомарно освобождает SRWLOCK на ожидание и захватывает обратно перед
// возвратом, поэтому guard логически всё время остаётся «держащим» лок.
class GlassConditionVariable
{
public:
    GlassConditionVariable() noexcept = default;
    GlassConditionVariable(const GlassConditionVariable&) = delete;
    GlassConditionVariable& operator=(const GlassConditionVariable&) = delete;
    GlassConditionVariable(GlassConditionVariable&&) = delete;
    GlassConditionVariable& operator=(GlassConditionVariable&&) = delete;

    void notify_one() noexcept { WakeConditionVariable(&cv_); }
    void notify_all() noexcept { WakeAllConditionVariable(&cv_); }

    void wait(GlassUniqueLock<GlassMutex>& lock) noexcept
    {
        (void)SleepConditionVariableSRW(&cv_, lock.native_handle(), INFINITE, 0);
    }

    template <class Predicate>
    void wait(GlassUniqueLock<GlassMutex>& lock, Predicate pred)
    {
        while (!pred())
        {
            (void)SleepConditionVariableSRW(&cv_, lock.native_handle(), INFINITE, 0);
        }
    }

    // dwMilliseconds=0 у SleepConditionVariableSRW — это INFINITE, поэтому
    // остаток таймаута клампим снизу в 1 мс (зерно сайтов — 8/200 мс).
    template <class Rep, class Period, class Predicate>
    bool wait_for(GlassUniqueLock<GlassMutex>& lock,
                  const std::chrono::duration<Rep, Period>& relTime,
                  Predicate pred)
    {
        const auto deadline = std::chrono::steady_clock::now() + relTime;
        while (!pred())
        {
            const auto now = std::chrono::steady_clock::now();
            if (now >= deadline)
                break;
            auto remainingMs = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - now).count();
            if (remainingMs < 1)
                remainingMs = 1;
            (void)SleepConditionVariableSRW(
                &cv_, lock.native_handle(), static_cast<DWORD>(remainingMs), 0);
        }
        return pred();
    }

    template <class Rep, class Period>
    void wait_for(GlassUniqueLock<GlassMutex>& lock,
                  const std::chrono::duration<Rep, Period>& relTime)
    {
        auto remainingMs =
            std::chrono::duration_cast<std::chrono::milliseconds>(relTime).count();
        if (remainingMs < 1)
            remainingMs = 1;
        (void)SleepConditionVariableSRW(
            &cv_, lock.native_handle(), static_cast<DWORD>(remainingMs), 0);
    }

private:
    CONDITION_VARIABLE cv_{};
};

// ── Once-инициализация на INIT_ONCE (аналог std::once_flag/std::call_once) ─
class GlassOnce
{
public:
    GlassOnce() noexcept = default;
    GlassOnce(const GlassOnce&) = delete;
    GlassOnce& operator=(const GlassOnce&) = delete;
    GlassOnce(GlassOnce&&) = delete;
    GlassOnce& operator=(GlassOnce&&) = delete;

    [[nodiscard]] PINIT_ONCE native_handle() noexcept { return &once_; }

private:
    INIT_ONCE once_ = INIT_ONCE_STATIC_INIT;
};

namespace GlassSyncDetail
{
    template <class Fn>
    struct OnceContext
    {
        Fn* fn = nullptr;
        std::exception_ptr error;
    };

    template <class Fn>
    BOOL CALLBACK OnceCallback(PINIT_ONCE, PVOID parameter, PVOID*) noexcept
    {
        auto* ctx = static_cast<OnceContext<Fn>*>(parameter);
        try
        {
            (*ctx->fn)();
        }
        catch (...)
        {
            // call_once не ставит флаг при исключении и пробрасывает его
            // вызывающему; повторяем то же через exception_ptr.
            ctx->error = std::current_exception();
            return FALSE;
        }
        return TRUE;
    }
}

// Бросает исключение из fn наружу (как std::call_once) и НЕ ставит флаг —
// следующий вызов повторит fn. Для noexcept-колбэков ветка catch недостижима.
template <class Fn>
void GlassCallOnce(GlassOnce& once, Fn&& fn)
{
    using DecayedFn = std::decay_t<Fn>;
    GlassSyncDetail::OnceContext<DecayedFn> ctx{&fn, nullptr};
    const BOOL ok = InitOnceExecuteOnce(
        once.native_handle(),
        &GlassSyncDetail::OnceCallback<DecayedFn>,
        &ctx,
        nullptr);
    if (!ok && ctx.error)
        std::rethrow_exception(ctx.error);
}
