/* Offline x64 stand-in for the VM function address. The mod hooks link_shader itself,
   including its original trampoline. The callback implements the fixture's stock trie. */
typedef void *(__cdecl *link_fn)(void *, void *);
static link_fn stock;
static void *resident;

__declspec(dllexport) void __cdecl set_stock(link_fn fn) { stock = fn; }
__declspec(dllexport) void __cdecl set_resident(void *runtime) { resident = runtime; }
__declspec(dllexport) __declspec(noinline) void * __cdecl stock_shader(void *cache, void *chain)
{
    return resident ? resident : stock(cache, chain);
}
__declspec(dllexport) __declspec(noinline) void * __cdecl link_shader(void *cache, void *chain)
{
    return stock_shader(cache, chain);
}
