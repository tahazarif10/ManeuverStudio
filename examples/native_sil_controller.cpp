// Minimal C++17 SIL1 reference. Uses only the C++ standard library.
#include <array>
#include <cmath>
#include <iostream>
#include <locale>
#include <sstream>
#include <string>

namespace {
bool number(const std::string& token, double& value) {
    std::istringstream input(token);
    input.imbue(std::locale::classic());
    return (input >> value) && input.eof() && std::isfinite(value);
}

template <std::size_t N>
bool sensor(std::istringstream& input, double now, std::array<double, N>& values, bool& valid) {
    std::string status, time, field;
    if (!(input >> status >> time) || (status != "0" && status != "1" && status != "2"))
        return false;
    double measured_at = 0;
    if (status == "0" ? time != "-" : (!number(time, measured_at) || measured_at < 0 || measured_at > now))
        return false;
    valid = status == "2";
    for (double& value : values) {
        if (!(input >> field) || (valid ? !number(field, value) : field != "-"))
            return false;
    }
    return true;
}
}  // namespace

int main() {
    std::cout.imbue(std::locale::classic());
    std::string line;
    unsigned long long sequence = 0;
    double previous_time = -1;
    while (std::getline(std::cin, line)) {
        std::istringstream input(line);
        input.imbue(std::locale::classic());
        std::string version, request, timestamp, extra;
        double time = 0;
        std::array<double, 6> imu{};
        std::array<double, 1> range{};
        bool imu_valid = false, range_valid = false;
        if (!(input >> version >> request >> timestamp) || version != "SIL1"
            || request != std::to_string(sequence) || !number(timestamp, time)
            || time < 0 || time <= previous_time
            || !sensor(input, time, imu, imu_valid) || !sensor(input, time, range, range_valid)
            || (input >> extra) || (range_valid && range[0] < 0))
            return 2;
        previous_time = time;

        // A short fixed thrust pulse, gated by actual onboard measurements.
        const bool pulse = time < 0.25 && imu_valid && range_valid && range[0] < 1
            && std::abs(imu[3]) < 1 && std::abs(imu[4]) < 1 && std::abs(imu[5]) < 1;
        const int rotor = pulse ? 3 : 0;
        std::cout << "SIL1 " << sequence++ << ' ' << rotor << ' ' << rotor
                  << ' ' << rotor << ' ' << rotor << '\n' << std::flush;
        if (!std::cout)
            return 3;
    }
    return std::cin.eof() ? 0 : 4;
}
