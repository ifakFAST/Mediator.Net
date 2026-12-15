SIMBA's cache of compiled models (tmp_asm_model_*, tmp_asm_alg_*, tmp_converter_*, ...),
mounted to /app/Simba/assemblyCache7. Keeping it outside the container avoids compiling
the models again after every container rebuild. It can be emptied at any time;
SIMBA recreates the files when needed.
