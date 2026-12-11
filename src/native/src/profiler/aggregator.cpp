#include "sherlock/profiler/aggregator.hpp"
#include "sherlock/profiler/utf8.hpp"

#include "sherlock/common/logger.hpp"
#include "sherlock/profiler/signature.hpp"
#include "sherlock/storage/profile.hpp"

#include <algorithm>
#include <cassert>
#include <cerrno>
#include <cstdio>
#include <cstdint>
#include <filesystem>
#include <limits>
#include <memory>
#include <mutex>
#include <optional>
#include <system_error>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <span>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#else
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace Sherlock {

namespace {

// Use a monotonic owner ID, not this: a new Aggregator may reuse a destroyed one's address.
struct ThreadShard {
    std::uint64_t ownerId = 0;
    Aggregator::Shard* shard = nullptr;
};
thread_local ThreadShard t_shard;

// Set once the thread's exit handler ran: a later allocation on the exiting thread records into the overflow shard,
// which needs no exit handler.
thread_local bool t_exited = false;

std::atomic<std::uint64_t> g_nextAggregatorId{1};

// Live aggregators by owner ID, so a thread that exits after its aggregator was destroyed doesn't touch it. Never
// destroyed: threads may exit while static objects are being destroyed.
struct Owners {
    std::mutex mutex;
    std::unordered_map<std::uint64_t, Aggregator*> live;
};
Owners& owners() {
    static Owners* owners = new Owners();
    return *owners;
}

// FNV-1a over the frame ids and the type: one call site can allocate several types.
std::uint64_t siteHash(std::span<const FrameId> frames, ClassID classId) {
    std::uint64_t h = 1469598103934665603ull;
    for (FrameId frame : frames) {
        h ^= frame;
        h *= 1099511628211ull;
    }
    return (h ^ static_cast<std::uint64_t>(classId)) * 1099511628211ull;
}

bool sameFrames(const std::vector<FrameId>& a, std::span<const FrameId> b) noexcept {
    return a.size() == b.size() &&
           (a.empty() || std::memcmp(a.data(), b.data(), a.size() * sizeof(FrameId)) == 0);
}

// The site with exactly these frames and type, or null.
Aggregator::Site* findSite(Aggregator::SiteMap& sites, std::uint64_t hash, std::span<const FrameId> frames, ClassID classId) {
    auto [first, last] = sites.equal_range(hash);
    for (auto it = first; it != last; ++it) {
        if (it->second.classId == classId && sameFrames(it->second.frames, frames)) {
            return &it->second;
        }
    }
    return nullptr;
}

// A TypeDef's metadata name as UTF-8, as ClrMD spells it; empty when it can't be read.
std::string typeDefName(IMetaDataImport* md, mdTypeDef typeDef, DWORD& flags) {
    std::vector<WCHAR> buffer(512);
    for (int attempt = 0; attempt < 2; ++attempt) {
        ULONG length = 0;
        if (FAILED(md->GetTypeDefProps(typeDef, buffer.data(), static_cast<ULONG>(buffer.size()), &length, &flags, nullptr)))
            return {};
        if (length <= buffer.size()) {
            std::span<const WCHAR> units(buffer.data(), length);
            units = units.first(static_cast<std::size_t>(std::ranges::find(units, WCHAR{0}) - units.begin()));
            return utf8(units, /*replaceInvalid*/ true).value_or(std::string());
        }
        buffer.resize(length);
    }
    return {};
}

// ClrMD-compatible primitive names; other element types need ClassID resolution.
const char* primitiveElementName(CorElementType t) {
    switch (t) {
        case ELEMENT_TYPE_BOOLEAN: return "System.Boolean";
        case ELEMENT_TYPE_CHAR:    return "System.Char";
        case ELEMENT_TYPE_I1:      return "System.SByte";
        case ELEMENT_TYPE_U1:      return "System.Byte";
        case ELEMENT_TYPE_I2:      return "System.Int16";
        case ELEMENT_TYPE_U2:      return "System.UInt16";
        case ELEMENT_TYPE_I4:      return "System.Int32";
        case ELEMENT_TYPE_U4:      return "System.UInt32";
        case ELEMENT_TYPE_I8:      return "System.Int64";
        case ELEMENT_TYPE_U8:      return "System.UInt64";
        case ELEMENT_TYPE_R4:      return "System.Single";
        case ELEMENT_TYPE_R8:      return "System.Double";
        case ELEMENT_TYPE_STRING:  return "System.String";
        case ELEMENT_TYPE_I:       return "System.IntPtr";
        case ELEMENT_TYPE_U:       return "System.UIntPtr";
        case ELEMENT_TYPE_OBJECT:  return "System.Object";
        default:                   return "";
    }
}

// A TypeDef's name and those of its enclosing types, outermost first. Generic arity markers ("`2") are kept;
// constructedTypeName replaces them with the type arguments.
std::vector<std::string> typeDefSegments(IMetaDataImport* md, mdTypeDef typeDef) {
    std::vector<std::string> segments;
    mdTypeDef cur = typeDef;
    for (;;) {
        DWORD flags = 0;
        std::string name = typeDefName(md, cur, flags);
        if (name.empty())
            break;
        segments.insert(segments.begin(), std::move(name));
        if (!IsTdNested(flags))
            break;
        mdTypeDef enclosing = 0;
        if (FAILED(md->GetNestedClassProps(cur, &enclosing)) || enclosing == cur)
            break;
        cur = enclosing;
    }
    return segments;
}

} // namespace

Aggregator::Aggregator(ICorProfilerInfo10* info, Logger* logger, MethodRegistry& methods)
    : info_(info), logger_(logger), methods_(methods),
      instanceId_(g_nextAggregatorId.fetch_add(1, std::memory_order_relaxed)) {
    std::lock_guard lock(owners().mutex);
    owners().live.emplace(instanceId_, this);
}

Aggregator::~Aggregator() {
    {
        std::lock_guard lock(owners().mutex);
        owners().live.erase(instanceId_);
    }
    for (std::atomic<Shard*>& slot : shards_) {
        delete slot.load(std::memory_order_acquire);
    }
}

thread_local Aggregator::ThreadExit Aggregator::threadExit_;

Aggregator::ThreadExit::~ThreadExit() {
    releaseThreadShard();
    t_exited = true;
}

void Aggregator::releaseThreadShard() noexcept {
    const ThreadShard held = std::exchange(t_shard, {});
    if (held.shard == nullptr) {
        return;
    }
    try {
        std::lock_guard lock(owners().mutex);
        auto it = owners().live.find(held.ownerId);
        if (it == owners().live.end() || held.shard == &it->second->overflow_) {
            return; // a destroyed aggregator freed its shards; the overflow shard stays shared
        }
        Aggregator& owner = *it->second;
        std::lock_guard shardsLock(owner.shardsMutex_);
        owner.freeShards_.push_back(held.shard);
    } catch (...) {
        // Out of memory growing the free list: the shard stays registered and is dumped, just not reused.
    }
}

std::size_t Aggregator::shardCount() const {
    return registeredShards().size();
}

// Reserve initial shard capacity; pending retains its capacity across GCs.
namespace {
#ifdef _WIN32
bool writeAll(HANDLE file, std::span<const std::byte> data) {
    while (!data.empty()) {
        const auto chunk = static_cast<DWORD>(std::min<std::size_t>(data.size(), 1u << 30));
        DWORD written = 0;
        if (WriteFile(file, data.data(), chunk, &written, nullptr) == 0 || written == 0) {
            return false;
        }
        data = data.subspan(written);
    }
    return true;
}
#else
bool writeAll(int fd, std::span<const std::byte> data) {
    while (!data.empty()) {
        const ssize_t n = ::write(fd, data.data(), data.size());
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            return false;
        }
        if (n == 0) {
            return false;
        }
        data = data.subspan(static_cast<std::size_t>(n));
    }
    return true;
}
#endif

// Streams a container to a new private file, buffers small writes, and syncs the same handle before closing.
bool writeAndSyncFile(const std::string& path, const storage::ContainerWriter& cw) {
    constexpr std::size_t kBufferSize = 1u << 20;
    std::vector<std::byte> buffer;
    buffer.reserve(kBufferSize);

#ifdef _WIN32
    HANDLE handle = CreateFileA(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }
#else
    const int handle = ::open(path.c_str(), O_WRONLY | O_CREAT | O_EXCL, S_IRUSR | S_IWUSR);
    if (handle < 0) {
        return false;
    }
#endif

    auto flushBuffer = [&]() -> bool {
        if (buffer.empty()) {
            return true;
        }
        const bool ok = writeAll(handle, buffer);
        buffer.clear();
        return ok;
    };

    bool ok = cw.writeWith([&](std::span<const std::byte> chunk) -> bool {
        if (chunk.size() >= kBufferSize) {
            return flushBuffer() && writeAll(handle, chunk);
        }
        if (buffer.size() + chunk.size() > kBufferSize && !flushBuffer()) {
            return false;
        }
        buffer.insert(buffer.end(), chunk.begin(), chunk.end());
        return true;
    });
    ok = ok && flushBuffer();
#ifdef _WIN32
    ok = ok && (FlushFileBuffers(handle) != 0);
    const bool closed = CloseHandle(handle) != 0;
#else
    ok = ok && (::fsync(handle) == 0);
    const bool closed = ::close(handle) == 0;
#endif
    return ok && closed;
}

// Flushes the rename that published a file. Windows' write-through move already did; some POSIX file systems can't
// sync a directory, which only weakens the guarantee.
void syncParentDirectory([[maybe_unused]] const std::string& path) {
#ifndef _WIN32
    std::string dir = std::filesystem::path(path).parent_path().string();
    const int fd = ::open(dir.empty() ? "." : dir.c_str(), O_RDONLY);
    if (fd >= 0) {
        (void)::fsync(fd);
        ::close(fd);
    }
#endif
}

constexpr std::size_t kSitesReserve = 4096;    // distinct allocation stacks per thread
constexpr std::size_t kPendingReserve = 2048;  // sampled objects awaiting their first GC
constexpr std::size_t kMaxRetainedScratch = 65536; // release scratch buffers grown by a large/full GC

template <typename T>
void clearAndTrim(std::vector<T>& v, std::size_t maxRetained = kMaxRetainedScratch) {
    v.clear();
    if (v.capacity() > maxRetained) {
        std::vector<T>().swap(v);
    }
}
} // namespace

Aggregator::Shard& Aggregator::localShard() {
    if (t_shard.ownerId != instanceId_) [[unlikely]] {
        if (t_exited) {
            return overflow_;
        }
        releaseThreadShard(); // one from another aggregator goes back to it
        t_shard = {instanceId_, &takeShard()};
        threadExit_.armed = true;
    }
    return *t_shard.shard;
}

Aggregator::Shard& Aggregator::takeShard() {
    std::lock_guard lock(shardsMutex_);
    if (!freeShards_.empty()) {
        Shard* shard = freeShards_.back();
        freeShards_.pop_back();
        return *shard;
    }
    const int count = shardCount_.load(std::memory_order_relaxed);
    if (count < kMaxShards) {
        auto* shard = new Shard();
        shard->sites.reserve(kSitesReserve);
        shard->pending.reserve(kPendingReserve);
        shards_[count].store(shard, std::memory_order_release);
        shardCount_.store(count + 1, std::memory_order_release);
        return *shard;
    }
    if (!overflowReported_ && logger_) {
        logger_->warn("more than {} threads are recording allocations at once; the others share one shard", kMaxShards);
    }
    overflowReported_ = true;
    return overflow_;
}

void Aggregator::record(std::span<const FrameId> frames, std::uint64_t bytes, ObjectID addr, ClassID classId) {
    const std::uint64_t hash = siteHash(frames, classId);
    Shard& shard = localShard();
    std::lock_guard lock(shard.mutex);

    Site* site = findSite(shard.sites, hash, frames, classId);
    if (site == nullptr) {
        Site fresh;
        fresh.frames.assign(frames.begin(), frames.end());
        fresh.classId = classId;
        site = &shard.sites.emplace(hash, std::move(fresh))->second;
    }

    site->alloc.count += 1;
    site->alloc.bytes += bytes;
    shard.pending.push_back({addr, bytes, site});
}

void Aggregator::beginGc() {
    survivorRanges_.clear();
    condemnedRanges_.clear();
    largeObjectRanges_.clear();
}

void Aggregator::noteCondemnedRange(ObjectID start, std::uint64_t length) {
    std::lock_guard<std::mutex> lock(noteMutex_); // Server GC: concurrent per-heap callbacks
    condemnedRanges_.emplace_back(static_cast<std::uint64_t>(start),
                                  static_cast<std::uint64_t>(start) + length);
}

void Aggregator::noteLargeObjectRange(ObjectID start, std::uint64_t length) {
    std::lock_guard<std::mutex> lock(noteMutex_);
    largeObjectRanges_.emplace_back(static_cast<std::uint64_t>(start),
                                    static_cast<std::uint64_t>(start) + length);
}

void Aggregator::noteSurvivorRange(ObjectID start, std::uint64_t length) {
    std::lock_guard<std::mutex> lock(noteMutex_);
    survivorRanges_.emplace_back(static_cast<std::uint64_t>(start),
                                 static_cast<std::uint64_t>(start) + length);
}

void Aggregator::noteMove(ObjectID oldStart, ObjectID newStart, std::uint64_t length) {
    // Test liveness at the old address before following the relocation.
    std::lock_guard<std::mutex> lock(noteMutex_);
    survivorRanges_.emplace_back(static_cast<std::uint64_t>(oldStart),
                                 static_cast<std::uint64_t>(oldStart) + length);
    if (correlate_)
        moves_.push_back({static_cast<std::uint64_t>(oldStart),
                          static_cast<std::uint64_t>(newStart), length});
}

ObjectID Aggregator::remap(ObjectID addr) const {
    return static_cast<ObjectID>(intervals::remap(static_cast<std::uint64_t>(addr), moves_));
}

bool Aggregator::survived(ObjectID addr) const {
    return intervals::inSortedRanges(static_cast<std::uint64_t>(addr), survivorRanges_);
}

bool Aggregator::condemned(ObjectID addr) const {
    return intervals::inSortedRanges(static_cast<std::uint64_t>(addr), condemnedRanges_);
}

bool Aggregator::inLargeObjectHeap(ObjectID addr) const {
    return intervals::inSortedRanges(static_cast<std::uint64_t>(addr), largeObjectRanges_);
}

std::uint32_t Aggregator::siteIdFor(Site* site) {
    if (site->liveSiteId == 0) {
        liveSites_.push_back(site);
        site->liveSiteId = static_cast<std::uint32_t>(liveSites_.size());
    }
    return site->liveSiteId;
}

void Aggregator::endGc() {
    std::unique_lock correlationLock(correlationMutex_, std::defer_lock);
    if (correlate_) {
        correlationLock.lock();
    }

    // Range queries require address order; skip sorting already-ordered callbacks.
    if (!std::is_sorted(survivorRanges_.begin(), survivorRanges_.end()))
        std::sort(survivorRanges_.begin(), survivorRanges_.end());
    if (!std::is_sorted(condemnedRanges_.begin(), condemnedRanges_.end()))
        std::sort(condemnedRanges_.begin(), condemnedRanges_.end());
    if (!std::is_sorted(largeObjectRanges_.begin(), largeObjectRanges_.end()))
        std::sort(largeObjectRanges_.begin(), largeObjectRanges_.end());
    if (correlate_ && !std::is_sorted(moves_.begin(), moves_.end(),
            [](const intervals::MoveRange& a, const intervals::MoveRange& b) { return a.oldStart < b.oldStart; }))
        std::sort(moves_.begin(), moves_.end(),
                  [](const intervals::MoveRange& a, const intervals::MoveRange& b) { return a.oldStart < b.oldStart; });

    // Uncondemned LOH/POH objects are alive even without an ephemeral-GC survivor report.
    if (correlate_)
        newSurvivors_.clear();
    for (Shard* shard : registeredShards()) {
        std::lock_guard shardLock(shard->mutex);
        for (const Pending& p : shard->pending) {
            bool aliveUnexamined = inLargeObjectHeap(p.addr) && !condemned(p.addr);
            if (survived(p.addr) || aliveUnexamined) {
                p.site->survived.count += 1;
                p.site->survived.bytes += p.bytes;
                if (correlate_)
                    newSurvivors_.push_back({static_cast<std::uint64_t>(remap(p.addr)), siteIdFor(p.site)});
            }
        }
        clearAndTrim(shard->pending);
    }

    if (correlate_) {
        // Sweep only the address window this GC could change; carry the rest verbatim.
        auto byAddr = [](const LiveEntry& a, const LiveEntry& b) { return a.addr < b.addr; };
        std::sort(newSurvivors_.begin(), newSurvivors_.end(), byAddr);

        // Window [windowStart, windowEnd). Empty condemnedRanges_ = whole heap condemned (full GC).
        std::uint64_t windowStart, windowEnd;
        if (condemnedRanges_.empty()) {
            windowStart = 0;
            windowEnd = std::numeric_limits<std::uint64_t>::max();
        } else {
            windowStart = condemnedRanges_.front().first;
            windowEnd = condemnedRanges_.back().second;
            // Include move targets and fresh survivors so the splice preserves global order.
            for (const intervals::MoveRange& m : moves_) {
                windowStart = std::min(windowStart, m.newStart);
                windowEnd = std::max(windowEnd, m.newStart + m.length);
            }
            if (!newSurvivors_.empty()) {
                windowStart = std::min(windowStart, newSurvivors_.front().addr);
                windowEnd = std::max(windowEnd, newSurvivors_.back().addr + 1);
            }
        }

        // Only regions overlapping [windowStart, windowEnd] can change.
        auto firstIt = liveRegions_.lower_bound(regionBase(windowStart));
        auto lastIt = (windowEnd == std::numeric_limits<std::uint64_t>::max())
            ? liveRegions_.end()
            : liveRegions_.upper_bound(regionBase(windowEnd));

        std::size_t firstLo = 0;
        std::size_t lastHi = 0;
        std::uint64_t lastBase = 0;
        std::vector<CompactEntry> lastSuffix;
        std::size_t extractedCount = 0;

        // Carry uncondemned objects, remap survivors and drop deaths. Cross-heap moves can
        // reorder addresses; record each descending transition for the subsequent run merge.
        intervals::ForwardCursor cursor(survivorRanges_, moves_, condemnedRanges_);
        windowScratch_.clear();
        runStarts_.clear();
        std::uint64_t prevAddr = 0;
        bool havePrev = false;

        if (firstIt != lastIt) {
            auto lastReg = std::prev(lastIt);
            if (firstIt->first < windowStart) {
                const std::uint32_t startOff = regionOffset(windowStart);
                firstLo = static_cast<std::size_t>(
                    std::lower_bound(firstIt->second.begin(), firstIt->second.end(), startOff,
                                     [](const CompactEntry& e, std::uint32_t v) { return e.offset < v; }) -
                    firstIt->second.begin());
            }
            lastBase = lastReg->first;
            if (windowEnd != std::numeric_limits<std::uint64_t>::max() && lastReg->first == regionBase(windowEnd)) {
                const std::uint32_t endOff = regionOffset(windowEnd);
                lastHi = static_cast<std::size_t>(
                    std::upper_bound(lastReg->second.begin(), lastReg->second.end(), endOff,
                                     [](std::uint32_t v, const CompactEntry& e) { return v < e.offset; }) -
                    lastReg->second.begin());
            } else {
                lastHi = lastReg->second.size();
            }

            for (auto it = firstIt; it != lastIt; ++it) {
                const std::uint64_t base = it->first;
                const auto& vec = it->second;
                const std::size_t lo = (it == firstIt) ? firstLo : 0;
                const std::size_t hi = (it == lastReg) ? lastHi : vec.size();
                extractedCount += (hi - lo);
                for (std::size_t i = lo; i < hi; ++i) {
                    const std::uint64_t addr = base + vec[i].offset;
                    std::uint64_t out;
                    if (!cursor.condemned(addr)) {
                        out = addr;
                    } else if (cursor.survived(addr)) {
                        out = cursor.remap(addr);
                    } else {
                        continue; // dead
                    }
                    if (!havePrev || out < prevAddr) {
                        runStarts_.push_back(windowScratch_.size()); // new ascending run
                    }
                    windowScratch_.push_back({out, vec[i].siteId});
                    prevAddr = out;
                    havePrev = true;
                }
            }

            if (lastHi < lastReg->second.size()) {
                lastSuffix.assign(lastReg->second.begin() + static_cast<std::ptrdiff_t>(lastHi), lastReg->second.end());
            }

            // Trim boundary prefix and remove all fully consumed regions.
            auto eraseFrom = firstIt;
            if (firstLo > 0) {
                firstIt->second.resize(firstLo);
                ++eraseFrom;
            }
            liveRegions_.erase(eraseFrom, lastIt);
        }

        // Merge remapped runs with fresh survivors unless the result is already sorted.
        std::vector<LiveEntry>* merged;
        std::size_t nRuns = runStarts_.size();
        if (nRuns <= 1 && newSurvivors_.empty()) {
            merged = &windowScratch_;
        } else {
            struct Run { const LiveEntry* cur; const LiveEntry* end; };
            static thread_local std::vector<Run> runs; // GC thread only; capacity retained
            runs.clear();
            for (std::size_t r = 0; r < nRuns; ++r) {
                std::size_t s = runStarts_[r];
                std::size_t e = (r + 1 < nRuns) ? runStarts_[r + 1] : windowScratch_.size();
                if (e > s) runs.push_back({windowScratch_.data() + s, windowScratch_.data() + e});
            }
            if (!newSurvivors_.empty())
                runs.push_back({newSurvivors_.data(), newSurvivors_.data() + newSurvivors_.size()});

            mergeOut_.clear();
            mergeOut_.reserve(windowScratch_.size() + newSurvivors_.size());
            // Lower-indexed runs win ties: carried survivors precede fresh ones,
            // so deduplication below preserves the carried identity.
            for (;;) {
                int best = -1;
                std::uint64_t bestAddr = 0;
                for (int r = 0; r < static_cast<int>(runs.size()); ++r) {
                    if (runs[r].cur == runs[r].end) continue;
                    if (best < 0 || runs[r].cur->addr < bestAddr) {
                        best = r;
                        bestAddr = runs[r].cur->addr;
                    }
                }
                if (best < 0) break;
                mergeOut_.push_back(*runs[best].cur++);
            }
            merged = &mergeOut_;
        }

        // Keep the carried identity when a fresh survivor has the same address.
        merged->erase(
            std::unique(merged->begin(), merged->end(),
                        [](const LiveEntry& a, const LiveEntry& b) { return a.addr == b.addr; }),
            merged->end());

        // Write the sorted window back into its 16 MiB regions.
        for (std::size_t i = 0; i < merged->size();) {
            const std::uint64_t base = regionBase((*merged)[i].addr);
            std::size_t j = i + 1;
            while (j < merged->size() && regionBase((*merged)[j].addr) == base) {
                ++j;
            }
            auto& dst = liveRegions_[base];
            dst.reserve(dst.size() + (j - i) + (base == lastBase ? lastSuffix.size() : 0));
            for (std::size_t k = i; k < j; ++k) {
                dst.push_back({regionOffset((*merged)[k].addr), (*merged)[k].siteId});
            }
            i = j;
        }
        if (!lastSuffix.empty()) {
            auto& dst = liveRegions_[lastBase];
            dst.insert(dst.end(), lastSuffix.begin(), lastSuffix.end());
        }
        liveCount_ = liveCount_ - extractedCount + merged->size();

#ifndef NDEBUG
        std::size_t checkCount = 0;
        for (const auto& [base, vec] : liveRegions_) {
            assert(!vec.empty() && "empty region must be erased");
            assert(std::is_sorted(vec.begin(), vec.end(),
                                  [](const CompactEntry& a, const CompactEntry& b) { return a.offset < b.offset; }) &&
                   "windowed endGc must leave every region sorted");
            checkCount += vec.size();
        }
        assert(checkCount == liveCount_ && "liveCount_ must match region totals");
#endif
        clearAndTrim(windowScratch_);
        clearAndTrim(mergeOut_);
        clearAndTrim(newSurvivors_);
        clearAndTrim(runStarts_);
    }

    survivorRanges_.clear();
    moves_.clear();
}

void Aggregator::countPendingAsSurvived() {
    std::unique_lock correlationLock(correlationMutex_, std::defer_lock);
    if (correlate_) {
        correlationLock.lock();
    }

    // Uncollected pending objects are still alive at shutdown.
    std::vector<std::uint64_t> touched;
    for (Shard* shard : registeredShards()) {
        std::lock_guard shardLock(shard->mutex);
        for (const Pending& p : shard->pending) {
            p.site->survived.count += 1;
            p.site->survived.bytes += p.bytes;
            if (correlate_) {
                const std::uint64_t addr = static_cast<std::uint64_t>(p.addr);
                const std::uint64_t base = regionBase(addr);
                auto& dst = liveRegions_[base];
                touched.push_back(base);
                dst.push_back({regionOffset(addr), siteIdFor(p.site)});
                ++liveCount_;
            }
        }
        clearAndTrim(shard->pending);
    }
    if (correlate_ && !touched.empty()) {
        std::sort(touched.begin(), touched.end());
        touched.erase(std::unique(touched.begin(), touched.end()), touched.end());
        for (std::uint64_t base : touched) {
            auto& vec = liveRegions_[base];
            const std::size_t before = vec.size();
            std::sort(vec.begin(), vec.end(),
                      [](const CompactEntry& a, const CompactEntry& b) { return a.offset < b.offset; });
            vec.erase(std::unique(vec.begin(), vec.end(),
                                  [](const CompactEntry& a, const CompactEntry& b) { return a.offset == b.offset; }),
                      vec.end());
            liveCount_ -= (before - vec.size());
        }
    }
}

std::vector<Aggregator::Shard*> Aggregator::registeredShards() const {
    std::vector<Shard*> result;
    const int count = shardCount_.load(std::memory_order_acquire);
    result.reserve(static_cast<std::size_t>(count) + 1);
    for (int i = 0; i < count; ++i) {
        result.push_back(shards_[i].load(std::memory_order_acquire));
    }
    result.push_back(&overflow_);
    return result;
}

Aggregator::SiteMap Aggregator::mergeShards(std::span<Shard* const> shards) {
    SiteMap merged;
    for (Shard* shard : shards) {
        for (auto& [hash, site] : shard->sites) {
            if (Site* existing = findSite(merged, hash, site.frames, site.classId)) {
                existing->alloc.count += site.alloc.count;
                existing->alloc.bytes += site.alloc.bytes;
                existing->survived.count += site.survived.count;
                existing->survived.bytes += site.survived.bytes;
            } else {
                merged.emplace(hash, site);
            }
        }
    }
    return merged;
}

void Aggregator::captureState(SiteMap& sites) {
    std::lock_guard snapshotLock(snapshotMutex_);
    std::vector<Shard*> shards = registeredShards();

    std::vector<std::unique_lock<std::mutex>> shardLocks;
    shardLocks.reserve(shards.size());
    for (Shard* shard : shards) {
        shardLocks.emplace_back(shard->mutex);
    }

    sites = mergeShards(shards);
}

// The methods of one profile write. Each frame is described once, and the writer keeps methods apart by
// identity (module MVID and token), so two different methods never share a record whatever their names.
class Aggregator::ProfileMethods {
public:
    ProfileMethods(const MethodRegistry& registry, storage::ProvenanceWriter& writer) : registry_(registry), writer_(writer) {}

    std::uint32_t stack(std::span<const FrameId> frames) {
        scratch_.clear();
        for (FrameId frame : frames) {
            scratch_.push_back(method(frame));
        }
        return writer_.internStack(scratch_);
    }

private:
    std::uint32_t method(FrameId frame) {
        auto [it, inserted] = indices_.try_emplace(frame, 0u);
        if (inserted) {
            const MethodRegistry::Method m = registry_.describe(frame);
            it->second = writer_.internMethod({m.name.mvid, m.token, m.name.module, m.name.ns, m.name.type, m.name.name,
                                               m.name.genericParameters, m.name.parameters, m.name.qualifiedParameters,
                                               m.name.returnType, m.name.qualifiedReturnType, m.problem});
        }
        return it->second;
    }

    const MethodRegistry& registry_;
    storage::ProvenanceWriter& writer_;
    std::unordered_map<FrameId, std::uint32_t> indices_;
    std::vector<std::uint32_t> scratch_;
};

void Aggregator::writeProfile(storage::ProvenanceWriter& pw, ProfileMethods& methods, const SiteMap& sites) {
    for (const auto& [hash, site] : sites) {
        const std::uint32_t stackId = methods.stack(site.frames);
        const std::uint32_t typeId = pw.internType(resolveTypeName(site.classId));
        pw.addAllocation(stackId, typeId, site.alloc.bytes, site.alloc.count, site.survived.bytes, site.survived.count);
    }
}

// A snapshot's unified provenance.slab: the allocation profile plus per-object correlation over one
// shared stack table. sl joins the correlation to a heap dump by address.
bool Aggregator::emitCorrelation(const std::string& path) noexcept {
    try {
        SiteMap merged;
        captureState(merged);

        storage::ProvenanceWriter pw;
        ProfileMethods methods(methods_, pw);
        writeProfile(pw, methods, merged);

        // Resolve each live site's stack outside correlationMutex_ (liveSites_ is append-only and immutable).
        std::vector<std::uint32_t> siteStack;
        std::vector<const Site*> sitesSnapshot;
        for (;;) {
            {
                std::lock_guard lock(correlationMutex_);
                if (siteStack.size() == liveSites_.size()) {
                    // Stream addresses and stacks directly from liveRegions_ without copying the live set.
                    storage::ContainerWriter cw(storage::SlabKind::Profile, storage::kProfileVersion);
                    pw.writeTo(cw);
                    const std::size_t totalObjects = liveCount_;
                    if (totalObjects > 0) {
                        constexpr std::size_t kChunk = 8192; // 64 KiB addresses / 32 KiB stacks
                        cw.addStream<std::uint64_t>(storage::SectionType::ObjectAddresses, totalObjects,
                            [this](const storage::ContainerWriter::ChunkSink& sink) {
                                std::vector<std::uint64_t> buf;
                                buf.reserve(kChunk);
                                for (const auto& [base, vec] : liveRegions_) {
                                    for (const CompactEntry& e : vec) {
                                        buf.push_back(base + e.offset);
                                        if (buf.size() == kChunk) {
                                            if (!sink(std::as_bytes(std::span(buf)))) {
                                                return false;
                                            }
                                            buf.clear();
                                        }
                                    }
                                }
                                return buf.empty() || sink(std::as_bytes(std::span(buf)));
                            });
                        cw.addStream<std::uint32_t>(storage::SectionType::ObjectStacks, totalObjects,
                            [this, &siteStack](const storage::ContainerWriter::ChunkSink& sink) {
                                std::vector<std::uint32_t> buf;
                                buf.reserve(kChunk);
                                for (const auto& [base, vec] : liveRegions_) {
                                    for (const CompactEntry& e : vec) {
                                        buf.push_back(siteStack[e.siteId - 1]);
                                        if (buf.size() == kChunk) {
                                            if (!sink(std::as_bytes(std::span(buf)))) {
                                                return false;
                                            }
                                            buf.clear();
                                        }
                                    }
                                }
                                return buf.empty() || sink(std::as_bytes(std::span(buf)));
                            });
                    }
                    if (!writeSlab(path, cw)) {
                        return false;
                    }
                    if (logger_) {
                        logger_->trace("wrote provenance ({} stacks, {} live objects) to {}", merged.size(), totalObjects, path);
                    }
                    return true;
                }
                sitesSnapshot.assign(liveSites_.begin() + static_cast<std::ptrdiff_t>(siteStack.size()), liveSites_.end());
            }
            for (const Site* site : sitesSnapshot) {
                siteStack.push_back(methods.stack(site->frames));
            }
        }
    } catch (const std::exception& ex) {
        if (logger_) {
            logger_->error("could not build provenance snapshot: {}", ex.what());
        }
    } catch (...) {
        if (logger_) {
            logger_->error("could not build provenance snapshot");
        }
    }
    return false;
}

// Exit-time (or live-flush) allocation aggregate: allocations only, no correlation.
bool Aggregator::dump(const std::string& path) noexcept {
    try {
        SiteMap merged;
        captureState(merged);
        storage::ProvenanceWriter pw;
        ProfileMethods methods(methods_, pw);
        writeProfile(pw, methods, merged);

        storage::ContainerWriter cw(storage::SlabKind::Profile, storage::kProfileVersion);
        pw.writeTo(cw);
        if (!writeSlab(path, cw)) {
            return false;
        }
        if (logger_) {
            logger_->trace("wrote {} stacks to {}", merged.size(), path);
        }
        return true;
    } catch (const std::exception& ex) {
        if (logger_) {
            logger_->error("could not build allocation snapshot: {}", ex.what());
        }
    } catch (...) {
        if (logger_) {
            logger_->error("could not build allocation snapshot");
        }
    }
    return false;
}

bool Aggregator::writeSlab(const std::string& path, const storage::ContainerWriter& cw) {
    const std::string temp =
        path + ".tmp-" + std::to_string(instanceId_) + "-" +
        std::to_string(writeSequence_.fetch_add(1, std::memory_order_relaxed));

    if (!writeAndSyncFile(temp, cw)) {
        std::remove(temp.c_str());
        if (logger_) {
            logger_->error("could not write profile output: {}", path);
        }
        return false;
    }

#ifdef _WIN32
    const bool published = MoveFileExA(
        temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
#else
    const bool published = std::rename(temp.c_str(), path.c_str()) == 0;
#endif
    if (!published) {
        std::remove(temp.c_str());
        if (logger_) {
            logger_->error("could not publish profile output: {}", path);
        }
        return false;
    }
    syncParentDirectory(path);
    return true;
}

const std::string& Aggregator::resolveTypeName(ClassID classId) {
    {
        std::lock_guard lock(typeNameMutex_);
        auto cached = typeNameCache_.find(classId);
        if (cached != typeNameCache_.end())
            return cached->second;
    }

    // CLR metadata calls and recursive array resolution must run outside the cache lock.
    std::string name = resolveTypeNameUncached(classId);
    std::lock_guard lock(typeNameMutex_);
    return typeNameCache_.emplace(classId, std::move(name)).first->second;
}

std::vector<Aggregator::LiveObjectInfo> Aggregator::inspectLiveObjects() const {
    std::lock_guard lock(correlationMutex_);
    std::vector<LiveObjectInfo> out;
    out.reserve(liveCount_);
    for (const auto& [base, vec] : liveRegions_) {
        for (const CompactEntry& entry : vec) {
            out.push_back({base + entry.offset, entry.siteId});
        }
    }
    return out;
}

std::string Aggregator::resolveTypeNameUncached(ClassID classId) {
    if (classId == 0 || info_ == nullptr)
        return "<unknown>";

    // Arrays have no TypeDef. Resolve jagged elements recursively and use ClrMD rank syntax.
    CorElementType elementType{};
    ClassID elementClass = 0;
    ULONG rank = 0;
    if (info_->IsArrayClass(classId, &elementType, &elementClass, &rank) == S_OK) {
        std::string element;
        if (elementType == ELEMENT_TYPE_FNPTR) {
            element = "System.IntPtr"; // ClrMD's name for function-pointer elements
        } else if (elementType == ELEMENT_TYPE_PTR) {
            element = "<pointer>"; // the profiling API doesn't expose the pointee, which ClrMD shows (System.Int32*)
        } else {
            // The element's own type first: an enum array reports its underlying primitive as the element type.
            if (elementClass != 0)
                element = resolveTypeName(elementClass);
            if (element.empty() || element == "<unknown>") {
                const char* primitive = primitiveElementName(elementType);
                element = primitive[0] != '\0' ? primitive : elementClass != 0 ? element : "System.Object";
            }
        }

        std::string brackets = "[";
        for (ULONG i = 1; i < rank; ++i)
            brackets += ',';
        brackets += ']';
        return element + brackets;
    }

    ModuleID moduleId = 0;
    mdTypeDef typeDef = 0;
    ClassID parent = 0;
    ULONG32 argumentCount = 0;
    std::vector<ClassID> argumentIds;
    // The first call reports the module, TypeDef and argument count; the CLR truncates to the buffer otherwise.
    HRESULT hr = info_->GetClassIDInfo2(classId, &moduleId, &typeDef, &parent, 0, &argumentCount, nullptr);
    if (SUCCEEDED(hr) && argumentCount > 0) {
        argumentIds.resize(argumentCount);
        hr = info_->GetClassIDInfo2(classId, &moduleId, &typeDef, &parent, argumentCount, &argumentCount, argumentIds.data());
    }
    if (FAILED(hr)) {
        // Without the arguments the open name ("List`1") is still better than nothing.
        argumentCount = 0;
        if (FAILED(info_->GetClassIDInfo(classId, &moduleId, &typeDef)))
            return "<unknown>";
    }
    if (typeDef == 0)
        return "<unknown>";

    IMetaDataImport* md = nullptr;
    if (FAILED(info_->GetModuleMetaData(moduleId, ofRead, IID_IMetaDataImport, (IUnknown**)&md)) || md == nullptr)
        return "<unknown>";
    std::vector<std::string> segments = typeDefSegments(md, typeDef);
    md->Release();
    if (segments.empty())
        return "<unknown>";

    std::vector<std::string> arguments;
    arguments.reserve(argumentCount);
    for (ULONG32 i = 0; i < argumentCount; ++i)
        arguments.push_back(resolveTypeName(argumentIds[i]));
    if (std::optional<std::string> constructed = signature::constructedTypeName(segments, arguments))
        return *constructed;

    std::string open;
    for (const std::string& segment : segments)
        open += (open.empty() ? "" : "+") + segment;
    return open;
}

} // namespace Sherlock
