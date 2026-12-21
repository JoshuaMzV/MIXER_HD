#include "presets.hpp"
#include <json.hpp>

#include <cmath>
#include <stdexcept>
#include <string>

namespace audiohd {
namespace {

using Json = nlohmann::json;
constexpr const char* referenceJson =
#include "presets.inc"
;

float number(const Json& value, float minimum, float maximum) {
    if (!value.is_number()) throw std::invalid_argument("Se esperaba un valor numérico");
    const float x = value.get<float>();
    if (!(x >= minimum && x <= maximum)) throw std::invalid_argument("Valor de preset fuera de rango");
    return x;
}

void tuple(const Json& value, std::size_t count) {
    if (!value.is_array() || value.size() != count) throw std::invalid_argument("Formato de preset inválido");
}

CompressorSettings compression(const Json& values) {
    tuple(values, 6);
    return {number(values[0], -80, 0), number(values[1], 1, 10), number(values[2], 0, 18),
            number(values[3], 1, 100), number(values[4], 10, 1000), number(values[5], 1, 50)};
}

Band band(const Json& values) {
    tuple(values, 5);
    const auto type = values[0].get<std::string>();
    const auto sections = values[4].get<unsigned>();
    if (!values[4].is_number_unsigned() || (sections != 1 && sections != 2 && sections != 4))
        throw std::invalid_argument("Pendiente de EQ de preset inválida");
    FilterType filter;
    if (type == "pk") filter = FilterType::peak;
    else if (type == "ls") filter = FilterType::lowShelf;
    else if (type == "hs") filter = FilterType::highShelf;
    else if (type == "hp") filter = FilterType::highPass;
    else if (type == "lp") filter = FilterType::lowPass;
    else throw std::invalid_argument("Tipo de EQ de preset inválido");
    if (sections > 1 && filter != FilterType::highPass && filter != FilterType::lowPass)
        throw std::invalid_argument("Solo HP y LP admiten varias secciones");
    return {filter, number(values[1], 20, 20000), number(values[2], 0.1f, 12),
            number(values[3], -24, 24), sections};
}

ChainSettings fromJson(const Json& item) {
    ChainSettings settings;
    auto read = [&](const char* key, float low, float high, float fallback) {
        return item.contains(key) ? number(item.at(key), low, high) : fallback;
    };
    const auto kind = item.at("kind").get<std::string>();
    if (kind == "game") settings.kind = ChainKind::game;
    else if (kind == "microphone") settings.kind = ChainKind::microphone;
    else throw std::invalid_argument("Cadena desconocida");
    settings.trimDb = read("trimDb", -12, 12, 0);
    settings.footsteps = read("footsteps", 0, 100, 0);
    if (item.contains("footstepLevelsDb")) {
        const auto& levels = item.at("footstepLevelsDb");
        tuple(levels, 4);
        settings.footstepThresholds = {number(levels[0], -100, -10), number(levels[1], -100, -10),
                                      number(levels[2], -100, -10), number(levels[3], -100, 0)};
    }
    settings.transientDb = read("transientDb", -6, 6, 0);
    settings.crossfeed = read("crossfeed", 0, 0.25f, 0);
    settings.gateThresholdDb = read("gateThresholdDb", -80, -10, -45);
    settings.multiband = item.value("multiband", false);
    settings.loudnessMatch = item.value("loudnessMatch", false);
    settings.gate = item.value("gate", false);
    settings.compressor = item.value("compressor", false);
    settings.limiter = item.value("limiter", true);
    if (item.contains("eq")) {
        const auto& eq = item.at("eq");
        if (!eq.is_array() || eq.size() > settings.eq.size())
            throw std::invalid_argument("Cantidad de bandas en preset inválida");
        for (const auto& row : eq) settings.eq[settings.eqCount++] = band(row);
    }
    if (item.contains("bands")) {
        const auto& bands = item.at("bands");
        tuple(bands, 3);
        for (std::size_t index = 0; index < settings.bands.size(); ++index)
            settings.bands[index] = compression(bands[index]);
    }
    if (item.contains("midUpward")) {
        const auto& values = item.at("midUpward");
        tuple(values, 3);
        settings.bands[1].upward = {number(values[0], -69, -10), number(values[1], 1, 10), number(values[2], 0, 6)};
    }
    if (item.contains("voice")) settings.voice = compression(item.at("voice"));
    return settings;
}

} // namespace

ChainSettings referencePreset(std::string_view id) {
    static const auto document = Json::parse(referenceJson);
    if (document.at("schemaVersion") != 1) throw std::invalid_argument("Versión de preset desconocida");
    for (const auto& item : document.at("presets"))
        if (item.at("id").get_ref<const std::string&>() == id || item.at("name").get_ref<const std::string&>() == id) return fromJson(item);
    throw std::invalid_argument("Preset desconocido: " + std::string(id));
}

} // namespace audiohd
