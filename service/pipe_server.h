#pragma once
// Local named-pipe server: broadcasts newline-delimited JSON to connected tray
// clients and receives simple text commands. A slow or dead client can never
// block the sampler: each client has its own thread and a bounded queue.

#include <windows.h>

#include <atomic>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "util.h"

namespace hs {

class PipeServer {
 public:
  using CommandHandler = std::function<void(const std::string& command)>;
  using BacklogProvider = std::function<std::vector<std::string>()>;

  PipeServer(std::wstring pipeName, CommandHandler onCommand, BacklogProvider backlog);
  ~PipeServer();
  PipeServer(const PipeServer&) = delete;
  PipeServer& operator=(const PipeServer&) = delete;

  void start();
  void stop();
  /// Queues `line` (without newline) for every connected client.
  void broadcast(const std::string& line);

 private:
  struct Client {
    UniqueHandle pipe;
    UniqueHandle wake;
    std::mutex mutex;
    std::deque<std::string> queue;
    std::atomic<bool> finished{false};
    std::thread thread;
  };

  void acceptLoop();
  void serve(Client& client);
  bool writeLine(Client& client, const std::string& line);
  void reapFinished();

  std::wstring pipeName_;
  CommandHandler onCommand_;
  BacklogProvider backlog_;
  UniqueHandle stopEvent_;
  std::mutex clientsMutex_;
  std::vector<std::unique_ptr<Client>> clients_;
  std::thread acceptThread_;
};

}  // namespace hs
