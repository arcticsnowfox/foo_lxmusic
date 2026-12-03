#include "../stdafx.h"
#include <fstream>

// A separate test component: the packaged foo_lxmusic.dll is loaded unchanged.
// Reads test-only lxmusic URIs from the portable host's v3-playback.m3u file.
DECLARE_COMPONENT_VERSION("LX playback integration test", "test", "Isolated host decoder validation");
VALIDATE_COMPONENT_FILENAME("foo_lx_playback_test.dll");

namespace {
class playback_test : public initquit {
public:
    void on_init() override {
        wchar_t executable[32768]{};
        GetModuleFileNameW(nullptr, executable, 32768);
        std::wstring root(executable);
        root.resize(root.find_last_of(L"\\/") + 1);
        const auto report = root + L"profile\\playback-test.txt";
        std::ofstream(report.c_str()) << "INIT\n";
        fb2k::inMainThread([root, report] {
            fb2k::splitTask([root, report] {
                std::ofstream output(report.c_str());
                try {
                    std::ifstream input((root + L"v3-playback.m3u").c_str());
                    std::string uri;
                    size_t count = 0;
                    while (std::getline(input, uri)) {
                        if (!uri.empty() && uri.back() == '\r') uri.pop_back();
                        if (uri.rfind("lxmusic://item/", 0) != 0) continue;
                        ++count;
                        int stage = 0;
                        try {
                        input_decoder::ptr decoder;
                        stage = 1;
                        input_entry::g_open_for_decoding(decoder, nullptr, uri.c_str(), fb2k::noAbort);
                        stage = 2;
                        decoder->initialize(0, input_flag_simpledecode, fb2k::noAbort);
                        stage = 3;
                        audio_chunk_impl chunk;
                        double seconds = 0;
                        while (seconds < 10 && decoder->run(chunk, fb2k::noAbort)) seconds += chunk.get_duration();
                        if (seconds < 10 || chunk.get_sample_rate() == 0 || chunk.get_channels() == 0)
                            throw std::runtime_error("No complete decoded audio interval");
                        stage = 4;
                        if (!decoder->can_seek()) throw std::runtime_error("Stream cannot seek");
                        stage = 5;
                        decoder->seek(120, fb2k::noAbort);
                        stage = 6;
                        if (!decoder->run(chunk, fb2k::noAbort) || chunk.get_sample_count() == 0)
                            throw std::runtime_error("No decoded audio after seeking past 120 seconds");
                        file_info_impl info;
                        decoder->get_info(0, info, fb2k::noAbort);
                        const auto source = info.meta_get("LX_SOURCE", 0);
                        const auto title = info.meta_get("TITLE", 0);
                        if (!title || std::string(title).find(" — ") == std::string::npos)
                            throw std::runtime_error("Stock title did not use the search-result display order");
                        if (info.meta_get("ARTIST", 0) || info.meta_get("ALBUM", 0))
                            throw std::runtime_error("Combined display retained separate artist or album metadata");
                        output << "TRACK " << count << " source=" << (source ? source : "unknown")
                            << " rate=" << chunk.get_sample_rate() << " channels=" << chunk.get_channels()
                            << " seconds=" << seconds << " seek120=OK\n" << std::flush;
                        } catch (...) {
                            output << "FAIL track=" << count << " stage=" << stage << "\n" << std::flush;
                            throw;
                        }
                    }
                    if (count != 4) throw std::runtime_error("Expected four platform tracks");
                    output << "PASS 4 packaged-component host decoder and seek checks\n" << std::flush;
                } catch (...) {
                    // Do not log exception text that could include a signed playback URL.
                    output << "FAIL host decoder check; inspect the isolated source and media tests\n" << std::flush;
                }
                fb2k::inMainThread([] { standard_commands::main_exit(); });
            });
        });
    }
};
static initquit_factory_t<playback_test> g_playback_test;
}
