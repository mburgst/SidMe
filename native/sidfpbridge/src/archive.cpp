// Unpacks a .7z archive for the HVSC download, with the public-domain C decoder
// of 7-Zip. HVSC packs its texts with PPMd and its tunes as one solid block.

#include "sidfp_bridge.h"

#include <climits>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <vector>

#include "7z.h"
#include "7zAlloc.h"
#include "7zCrc.h"
#include "7zTypes.h"
#include "Bcj2.h"

namespace
{
    constexpr size_t ReadBuffer = size_t(1) << 18;

    /// The archive as the decoder reads it. Every read reports its position, which
    /// is the only sign of life while a block is decoded, and can end the job.
    struct ArchiveStream
    {
        ISeekInStream vt;   // first: the decoder hands back a pointer to it
        std::ifstream file;
        SidFpUnpackCallback callback;
        void* context;
        bool cancelled = false;

        static ArchiveStream& of(ISeekInStreamPtr stream)
        {
            return *reinterpret_cast<ArchiveStream*>(const_cast<ISeekInStream*>(stream));
        }

        static SRes read(ISeekInStreamPtr stream, void* buffer, size_t* size)
        {
            ArchiveStream& self = of(stream);
            if (*size == 0)
                return SZ_OK;
            self.file.clear();
            self.file.read(static_cast<char*>(buffer), static_cast<std::streamsize>(*size));
            *size = static_cast<size_t>(self.file.gcount());
            if (self.file.bad())
                return SZ_ERROR_READ;

            const std::streamoff position = self.file.eof() ? -1 : static_cast<std::streamoff>(self.file.tellg());
            if (position >= 0 && self.callback(self.context, nullptr, 0, nullptr, static_cast<uint64_t>(position)) != 0)
            {
                self.cancelled = true;
                return SZ_ERROR_PROGRESS;
            }
            return SZ_OK;
        }

        static SRes seek(ISeekInStreamPtr stream, Int64* position, ESzSeek origin)
        {
            ArchiveStream& self = of(stream);
            self.file.clear();
            self.file.seekg(static_cast<std::streamoff>(*position),
                origin == SZ_SEEK_SET ? std::ios::beg : origin == SZ_SEEK_CUR ? std::ios::cur : std::ios::end);
            *position = static_cast<Int64>(self.file.tellg());
            return self.file.fail() ? SZ_ERROR_READ : SZ_OK;
        }
    };

    /// The decoder's own memory, released on every way out.
    struct Decoder
    {
        ISzAlloc alloc{SzAlloc, SzFree};
        CLookToRead2 look{};
        CSzArEx archive{};
        std::vector<Byte> buffer = std::vector<Byte>(ReadBuffer);
        // The solid block unpacked last, as SzArEx_Extract keeps it.
        UInt32 blockIndex = UINT32_MAX;
        Byte* block = nullptr;
        size_t blockSize = 0;

        explicit Decoder(ArchiveStream& stream)
        {
            LookToRead2_CreateVTable(&look, False);
            look.buf = buffer.data();
            look.bufSize = buffer.size();
            look.realStream = &stream.vt;
            LookToRead2_INIT(&look)
            SzArEx_Init(&archive);
        }

        ~Decoder()
        {
            ISzAlloc_Free(&alloc, block);
            SzArEx_Free(&archive, &alloc);
        }

        Decoder(const Decoder&) = delete;
        Decoder& operator=(const Decoder&) = delete;

        SRes takeBlock(UInt32 index);

    private:
        SRes decodeBranched(const CSzFolder& folder, UInt32 index, Byte* target, size_t targetSize);
        SRes decodeStream(UInt32 index, UInt32 packStream, const CSzCoderInfo* coder, UInt64 size, Byte* target);
    };

    constexpr UInt32 MethodBcj2 = 0x0303011B;

    /// Unpacks a block whose data went through 7-Zip's x86 filter BCJ2, which the
    /// 7-Zip program does by itself when the first file looks like code; HVSC's own
    /// archive of tunes is one. The C decoder only knows the arrangement with all
    /// the filter's inputs compressed, this one takes each as it comes. Any other
    /// block is left to SzArEx_Extract.
    SRes Decoder::takeBlock(UInt32 index)
    {
        if (index == UINT32_MAX || index == blockIndex)
            return SZ_OK;

        const CSzAr& db = archive.db;
        CSzData data;
        data.Data = db.CodersData + db.FoCodersOffsets[index];
        data.Size = db.FoCodersOffsets[size_t(index) + 1] - db.FoCodersOffsets[index];
        CSzFolder folder;
        RINOK(SzGetNextFolderItem(&folder, &data))
        if (folder.Coders[folder.UnpackStream].MethodID != MethodBcj2 || folder.Coders[folder.UnpackStream].NumStreams != 4)
            return SZ_OK;

        ISzAlloc_Free(&alloc, block);
        block = nullptr;
        blockIndex = UINT32_MAX;
        const UInt64 size = SzAr_GetFolderUnpackSize(&db, index);
        if (size == 0 || size > SIZE_MAX)
            return SZ_ERROR_UNSUPPORTED;
        blockSize = static_cast<size_t>(size);
        block = static_cast<Byte*>(ISzAlloc_Alloc(&alloc, blockSize));
        if (block == nullptr)
            return SZ_ERROR_MEM;
        RINOK(decodeBranched(folder, index, block, blockSize))
        blockIndex = index;
        return SZ_OK;
    }

    SRes Decoder::decodeBranched(const CSzFolder& folder, UInt32 index, Byte* target, size_t targetSize)
    {
        const CSzAr& db = archive.db;
        const UInt64* packPositions = db.PackPositions + db.FoStartPackStreamIndex[index];
        const UInt64* coderSizes = db.CoderUnpackSizes + db.FoToCoderUnpackSizes[index];

        // A coder's inputs are numbered through all coders in order.
        const auto firstInput = [&](UInt32 coder)
        {
            UInt32 first = 0;
            for (UInt32 i = 0; i < coder; i++)
                first += folder.Coders[i].NumStreams;
            return first;
        };
        const auto packStreamOf = [&](UInt32 input)
        {
            for (UInt32 i = 0; i < folder.NumPackStreams; i++)
                if (folder.PackStreams[i] == input)
                    return i;
            return UINT32_MAX;
        };

        CBcj2Dec filter{};
        std::vector<Byte> side[BCJ2_NUM_STREAMS];
        UInt64 total = 0;
        for (UInt32 i = 0; i < BCJ2_NUM_STREAMS; i++)
        {
            const UInt32 input = firstInput(folder.UnpackStream) + i;
            const CSzCoderInfo* coder = nullptr;
            UInt32 packStream = packStreamOf(input);
            UInt64 size = 0;
            if (packStream != UINT32_MAX)
            {
                size = packPositions[size_t(packStream) + 1] - packPositions[packStream];
            }
            else
            {
                for (UInt32 bond = 0; bond < folder.NumBonds; bond++)
                {
                    if (folder.Bonds[bond].InIndex != input)
                        continue;
                    const UInt32 from = folder.Bonds[bond].OutIndex;
                    coder = &folder.Coders[from];
                    size = coderSizes[from];
                    packStream = packStreamOf(firstInput(from));
                }
                if (coder == nullptr || coder->NumStreams != 1 || packStream == UINT32_MAX)
                    return SZ_ERROR_UNSUPPORTED;
            }

            // The first and by far largest input goes to the end of the target: the
            // filter reads it there while writing from the start, never overtaking it.
            Byte* buffer;
            if (i == BCJ2_STREAM_MAIN)
            {
                if (size > targetSize)
                    return SZ_ERROR_DATA;
                buffer = target + (targetSize - static_cast<size_t>(size));
            }
            else
            {
                if (size > targetSize)
                    return SZ_ERROR_DATA;
                side[i].resize(static_cast<size_t>(size));
                buffer = side[i].data();
            }
            if (i != BCJ2_STREAM_RC)
                total += size;
            if ((i == BCJ2_STREAM_CALL || i == BCJ2_STREAM_JUMP) && (size & 3) != 0)
                return SZ_ERROR_DATA;
            if (size > 0)
                RINOK(decodeStream(index, packStream, coder, size, buffer))
            filter.bufs[i] = buffer;
            filter.lims[i] = buffer + static_cast<size_t>(size);
        }
        if (total != targetSize)
            return SZ_ERROR_DATA;

        filter.dest = target;
        filter.destLim = target + targetSize;
        Bcj2Dec_Init(&filter);
        RINOK(Bcj2Dec_Decode(&filter))
        for (UInt32 i = 0; i < BCJ2_NUM_STREAMS; i++)
            if (filter.bufs[i] != filter.lims[i])
                return SZ_ERROR_DATA;
        return filter.dest == filter.destLim && Bcj2Dec_IsMaybeFinished(&filter) ? SZ_OK : SZ_ERROR_DATA;
    }

    /// Unpacks one stream with one coder, null for a stored one, by describing it to
    /// the C decoder as an archive with that single block.
    SRes Decoder::decodeStream(UInt32 index, UInt32 packStream, const CSzCoderInfo* coder, UInt64 size, Byte* target)
    {
        const CSzAr& db = archive.db;
        const UInt32 method = coder != nullptr ? coder->MethodID : 0;
        std::vector<Byte> description{1, 0x24,
            static_cast<Byte>(method >> 24), static_cast<Byte>(method >> 16), static_cast<Byte>(method >> 8), static_cast<Byte>(method),
            coder != nullptr ? coder->PropsSize : static_cast<Byte>(0)};
        if (coder != nullptr)
        {
            const Byte* properties = db.CodersData + db.FoCodersOffsets[index] + coder->PropsOffset;
            description.insert(description.end(), properties, properties + coder->PropsSize);
        }

        size_t codersOffsets[] = {0, description.size()};
        UInt32 packStreams[] = {0, 1};
        UInt32 unpackSizes[] = {0, 1};
        Byte mainSize[] = {0};
        CSzAr single{};
        single.NumPackStreams = 1;
        single.NumFolders = 1;
        single.PackPositions = db.PackPositions + db.FoStartPackStreamIndex[index] + packStream;
        single.FoCodersOffsets = codersOffsets;
        single.FoStartPackStreamIndex = packStreams;
        single.FoToCoderUnpackSizes = unpackSizes;
        single.FoToMainUnpackSizeIndex = mainSize;
        single.CoderUnpackSizes = &size;
        single.CodersData = description.data();
        return SzAr_DecodeFolder(&single, 0, &look.vt, archive.dataPos, target, static_cast<size_t>(size), &alloc);
    }

    int32_t unpack(const char* archivePath, SidFpUnpackCallback callback, void* context)
    {
        CrcGenerateTable();   // the same table each time

        ArchiveStream stream{};
        stream.vt.Read = &ArchiveStream::read;
        stream.vt.Seek = &ArchiveStream::seek;
        stream.callback = callback;
        stream.context = context;
        stream.file.open(std::filesystem::u8path(archivePath), std::ios::binary);
        if (!stream.file)
            return SIDFP_UNPACK_UNREADABLE;

        const auto failure = [&](SRes result)
        {
            return stream.cancelled ? SIDFP_UNPACK_CANCELLED
                : result == SZ_ERROR_MEM ? SIDFP_UNPACK_NO_MEMORY
                : result == SZ_ERROR_UNSUPPORTED ? SIDFP_UNPACK_UNSUPPORTED
                : result == SZ_ERROR_READ ? SIDFP_UNPACK_UNREADABLE
                : SIDFP_UNPACK_DAMAGED;
        };

        Decoder decoder(stream);
        if (const SRes opened = SzArEx_Open(&decoder.archive, &decoder.look.vt, &decoder.alloc, &decoder.alloc); opened != SZ_OK)
            return failure(opened);

        std::vector<UInt16> name;
        for (UInt32 i = 0; i < decoder.archive.NumFiles; i++)
        {
            if (SzArEx_IsDir(&decoder.archive, i))
                continue;

            // The length counts the closing zero.
            name.resize(SzArEx_GetFileNameUtf16(&decoder.archive, i, nullptr));
            SzArEx_GetFileNameUtf16(&decoder.archive, i, name.data());

            size_t offset = 0, size = 0;
            SRes result = decoder.takeBlock(decoder.archive.FileToFolder[i]);
            if (result == SZ_OK)
                result = SzArEx_Extract(&decoder.archive, &decoder.look.vt, i, &decoder.blockIndex,
                    &decoder.block, &decoder.blockSize, &offset, &size, &decoder.alloc, &decoder.alloc);
            if (result != SZ_OK)
                return failure(result);

            static const uint8_t nothing = 0;
            if (callback(context, name.data(), static_cast<int32_t>(name.size() - 1),
                    size > 0 ? decoder.block + offset : &nothing, size) != 0)
                return SIDFP_UNPACK_CANCELLED;
        }
        return SIDFP_UNPACK_OK;
    }
}

SIDFP_API int32_t sidfp_unpack_7z(const char* archivePath, SidFpUnpackCallback callback, void* context)
{
    if (archivePath == nullptr || callback == nullptr)
        return SIDFP_UNPACK_UNREADABLE;
    try
    {
        return unpack(archivePath, callback, context);
    }
    catch (const std::bad_alloc&)
    {
        return SIDFP_UNPACK_NO_MEMORY;
    }
    catch (...)
    {
        return SIDFP_UNPACK_UNREADABLE;
    }
}
