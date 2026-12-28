// Minimal SIL2 camera receiver. It validates and consumes raw BGR8 and commands zero.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <iostream>
#include <locale>
#include <sstream>
#include <string>
#include <vector>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

namespace {
constexpr unsigned max_width = 1920;
constexpr unsigned max_height = 1080;
constexpr std::size_t max_payload = max_width * max_height * 3;

bool number(const std::string& token, double& value) {
    std::istringstream input(token);
    input.imbue(std::locale::classic());
    return (input >> value) && input.eof() && std::isfinite(value);
}

bool sensor(std::istringstream& input, double now, unsigned count) {
    std::string status, time, field;
    double value = 0;
    if (!(input >> status >> time) || (status != "0" && status != "1" && status != "2"))
        return false;
    if (status == "0" ? time != "-" : (!number(time, value) || value < 0 || value > now))
        return false;
    for (unsigned i = 0; i < count; ++i) {
        if (!(input >> field) || (status == "2" ? !number(field, value) : field != "-"))
            return false;
    }
    return true;
}
}  // namespace

int main() {
    const char* audit_flag = std::getenv("MANEUVER_SIL_CAMERA_AUDIT");
    const bool audit = audit_flag != nullptr && std::string(audit_flag) == "1";
#ifdef _WIN32
    if (_setmode(_fileno(stdin), _O_BINARY) == -1 || (audit && _setmode(_fileno(stderr), _O_BINARY) == -1))
        return 3;
#endif
    std::ios::sync_with_stdio(false);
    std::cin.tie(nullptr);
    std::cout.imbue(std::locale::classic());

    char header[513];
    std::vector<char> pixels;
    unsigned long long sequence = 0;
    double previous_time = -1;
    while (std::cin.getline(header, sizeof(header))) {
        if (std::cin.eof())
            return 2;  // Unterminated header.
        const std::string line(header, static_cast<std::size_t>(std::cin.gcount() - 1));
        if (line.find('\0') != std::string::npos)
            return 2;
        std::istringstream input(line);
        input.imbue(std::locale::classic());
        std::string version, request, sim_time, status, frame_time, format, extra;
        unsigned width = 0, height = 0, stride = 0;
        std::size_t bytes = 0;
        double now = 0, sampled_at = 0;
        if (!(input >> version >> request >> sim_time) || version != "SIL2"
            || request != std::to_string(sequence) || !number(sim_time, now) || now < 0 || now <= previous_time
            || !sensor(input, now, 6) || !sensor(input, now, 1)
            || !(input >> status >> frame_time >> width >> height >> stride >> format >> bytes)
            || (input >> extra) || (status != "0" && status != "1" && status != "2")
            || (status == "0" ? frame_time != "-" : (!number(frame_time, sampled_at) || sampled_at != now)))
            return 2;
        previous_time = now;

        if (status == "2") {
            if (width == 0 || width > max_width || height == 0 || height > max_height
                || stride != width * 3 || bytes != static_cast<std::size_t>(stride) * height
                || bytes > max_payload || format != "BGR8")
                return 2;
            pixels.resize(bytes);
            if (!std::cin.read(pixels.data(), static_cast<std::streamsize>(bytes)))
                return 2;
        } else if (width != 0 || height != 0 || stride != 0 || bytes != 0 || format != "-") {
            return 2;
        }

        if (audit) {
            // Optional verification stream: mirror only what was actually read.
            std::cerr << line << '\n';
            if (bytes)
                std::cerr.write(pixels.data(), static_cast<std::streamsize>(bytes));
            std::cerr << std::flush;
            if (!std::cerr)
                return 3;
        }
        std::cout << "SIL2 " << sequence++ << " 0 0 0 0\n" << std::flush;
        if (!std::cout)
            return 3;
    }
    return std::cin.eof() && std::cin.gcount() == 0 ? 0 : 2;
}
