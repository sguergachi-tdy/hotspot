#include "pipe_server.h"

#include <sddl.h>

namespace hs {

namespace {
constexpr size_t kMaxClients = 8;
constexpr size_t kMaxQueuedLines = 64;
constexpr size_t kMaxCommandLength = 512;
constexpr DWORD kOutBufferBytes = 64 * 1024;
constexpr DWORD kInBufferBytes = 4 * 1024;
constexpr DWORD kWriteTimeoutMs = 5'000;
constexpr DWORD kRetryDelayMs = 5'000;
constexpr DWORD kPollMs = 1'000;
// SYSTEM, Administrators and the pipe owner: full. Interactive users: read +
// write data only (0x12008B excludes FILE_CREATE_PIPE_INSTANCE to prevent squatting).
constexpr wchar_t kPipeSddl[] = L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;OW)(A;;0x12008B;;;IU)";

/// Waits for an overlapped operation; cancels it on stop/timeout. Returns bytes or -1.
long long completeIo(HANDLE pipe, OVERLAPPED& ov, HANDLE stopEvent, DWORD timeoutMs) {
  const HANDLE waits[] = {ov.hEvent, stopEvent};
  const DWORD result = WaitForMultipleObjects(2, waits, FALSE, timeoutMs);
  DWORD bytes = 0;
  if (result != WAIT_OBJECT_0) {
    CancelIoEx(pipe, &ov);
    GetOverlappedResult(pipe, &ov, &bytes, TRUE);
    return -1;
  }
  return GetOverlappedResult(pipe, &ov, &bytes, FALSE) ? static_cast<long long>(bytes) : -1;
}
}  // namespace

PipeServer::PipeServer(std::wstring pipeName, CommandHandler onCommand, BacklogProvider backlog)
    : pipeName_(std::move(pipeName)),
      onCommand_(std::move(onCommand)),
      backlog_(std::move(backlog)),
      stopEvent_(CreateEventW(nullptr, TRUE, FALSE, nullptr)) {}

PipeServer::~PipeServer() { stop(); }

void PipeServer::start() {
  if (acceptThread_.joinable()) return;
  ResetEvent(stopEvent_.get());
  acceptThread_ = std::thread([this] { acceptLoop(); });
}

void PipeServer::stop() {
  if (!acceptThread_.joinable()) return;
  SetEvent(stopEvent_.get());
  acceptThread_.join();
  std::lock_guard lock(clientsMutex_);
  for (auto& client : clients_) client->thread.join();
  clients_.clear();
}

void PipeServer::broadcast(const std::string& line) {
  std::lock_guard lock(clientsMutex_);
  for (auto& client : clients_) {
    std::lock_guard clientLock(client->mutex);
    if (client->queue.size() >= kMaxQueuedLines) client->queue.pop_front();
    client->queue.push_back(line);
    SetEvent(client->wake.get());
  }
}

void PipeServer::reapFinished() {
  std::lock_guard lock(clientsMutex_);
  std::erase_if(clients_, [](std::unique_ptr<Client>& c) {
    if (!c->finished) return false;
    c->thread.join();
    return true;
  });
}

void PipeServer::acceptLoop() {
  PSECURITY_DESCRIPTOR descriptor = nullptr;
  if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(kPipeSddl, SDDL_REVISION_1, &descriptor, nullptr)) {
    logger::error("pipe: invalid security descriptor (error {})", GetLastError());
    return;
  }
  SECURITY_ATTRIBUTES security{sizeof(security), descriptor, FALSE};
  UniqueHandle connectEvent(CreateEventW(nullptr, TRUE, FALSE, nullptr));
  bool firstInstance = true;

  while (WaitForSingleObject(stopEvent_.get(), 0) == WAIT_TIMEOUT) {
    reapFinished();
    {
      std::lock_guard lock(clientsMutex_);
      if (clients_.size() >= kMaxClients) {
        WaitForSingleObject(stopEvent_.get(), kPollMs);
        continue;
      }
    }

    const DWORD openMode = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (firstInstance ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
    UniqueHandle pipe(CreateNamedPipeW(pipeName_.c_str(), openMode,
                                       PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                                       PIPE_UNLIMITED_INSTANCES, kOutBufferBytes, kInBufferBytes, 0, &security));
    if (!pipe) {
      logger::error("pipe: CreateNamedPipe failed (error {}); retrying", GetLastError());
      WaitForSingleObject(stopEvent_.get(), kRetryDelayMs);
      continue;
    }
    firstInstance = false;

    OVERLAPPED ov{};
    ov.hEvent = connectEvent.get();
    ResetEvent(ov.hEvent);
    bool connected = ConnectNamedPipe(pipe.get(), &ov) != FALSE;
    const DWORD error = GetLastError();
    if (!connected && error == ERROR_IO_PENDING) connected = completeIo(pipe.get(), ov, stopEvent_.get(), INFINITE) >= 0;
    else if (!connected && error == ERROR_PIPE_CONNECTED) connected = true;
    if (!connected) continue;

    auto client = std::make_unique<Client>();
    client->pipe = std::move(pipe);
    client->wake.reset(CreateEventW(nullptr, FALSE, FALSE, nullptr));
    for (std::string& line : backlog_()) client->queue.push_back(std::move(line));
    Client* raw = client.get();
    client->thread = std::thread([this, raw] {
      serve(*raw);
      raw->finished = true;
    });
    std::lock_guard lock(clientsMutex_);
    clients_.push_back(std::move(client));
  }
  LocalFree(descriptor);
}

bool PipeServer::writeLine(Client& client, const std::string& line) {
  const std::string framed = line + "\n";
  UniqueHandle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
  OVERLAPPED ov{};
  ov.hEvent = event.get();
  DWORD written = 0;
  if (WriteFile(client.pipe.get(), framed.data(), static_cast<DWORD>(framed.size()), &written, &ov)) return written == framed.size();
  if (GetLastError() != ERROR_IO_PENDING) return false;
  return completeIo(client.pipe.get(), ov, stopEvent_.get(), kWriteTimeoutMs) == static_cast<long long>(framed.size());
}

void PipeServer::serve(Client& client) {
  UniqueHandle readEvent(CreateEventW(nullptr, TRUE, FALSE, nullptr));
  char buffer[512];
  std::string partial;
  OVERLAPPED readOv{};
  bool readPending = false;
  bool alive = true;
  SetEvent(client.wake.get());  // flush the backlog immediately

  while (alive) {
    if (!readPending) {
      readOv = {};
      readOv.hEvent = readEvent.get();
      ResetEvent(readEvent.get());
      DWORD bytes = 0;
      if (ReadFile(client.pipe.get(), buffer, sizeof(buffer), &bytes, &readOv)) {
        SetEvent(readEvent.get());
      } else if (GetLastError() != ERROR_IO_PENDING) {
        break;
      }
      readPending = true;
    }

    const HANDLE waits[] = {stopEvent_.get(), readEvent.get(), client.wake.get()};
    const DWORD signaled = WaitForMultipleObjects(3, waits, FALSE, INFINITE);
    if (signaled == WAIT_OBJECT_0 + 1) {
      DWORD bytes = 0;
      readPending = false;
      if (!GetOverlappedResult(client.pipe.get(), &readOv, &bytes, FALSE) || bytes == 0) break;
      partial.append(buffer, bytes);
      for (size_t newline; (newline = partial.find('\n')) != std::string::npos;) {
        if (newline > kMaxCommandLength) {
          logger::warn("pipe: oversized command; disconnecting client");
          alive = false;
          break;
        }
        std::string command = partial.substr(0, newline);
        partial.erase(0, newline + 1);
        while (!command.empty() && (command.back() == '\r' || command.back() == ' ')) command.pop_back();
        if (!command.empty()) onCommand_(command);
      }
      if (partial.size() > kMaxCommandLength) {
        logger::warn("pipe: incomplete oversized command; disconnecting client");
        break;
      }
    } else if (signaled == WAIT_OBJECT_0 + 2) {
      std::deque<std::string> lines;
      {
        std::lock_guard lock(client.mutex);
        lines.swap(client.queue);
      }
      for (const std::string& line : lines) {
        if (!writeLine(client, line)) {
          alive = false;
          break;
        }
      }
    } else {
      break;
    }
  }

  if (readPending) {
    DWORD bytes = 0;
    CancelIoEx(client.pipe.get(), &readOv);
    GetOverlappedResult(client.pipe.get(), &readOv, &bytes, TRUE);
  }
  DisconnectNamedPipe(client.pipe.get());
}

}  // namespace hs
