#include "OrchestratorDerivedDirt.h"

#include "Materials/Material.h"
#include "Misc/PackageName.h"
#include "Misc/Paths.h"
#include "UObject/Package.h"
#include "UObject/UObjectIterator.h"

namespace OrchestratorDerivedDirtPrivate
{
	static bool IsEngineContent(const UPackage* Package)
	{
		FString Filename;
		if (!FPackageName::TryConvertLongPackageNameToFilename(Package->GetName(), Filename))
		{
			return false;
		}

		return FPaths::IsUnderDirectory(FPaths::ConvertRelativePathToFull(Filename), FPaths::ConvertRelativePathToFull(FPaths::EngineDir()));
	}
}

FOrchestratorDerivedDirt::FOrchestratorDerivedDirt()
{
	MarkedDirtyHandle = UPackage::PackageMarkedDirtyEvent.AddRaw(this, &FOrchestratorDerivedDirt::OnMarkedDirty);
	DirtyStateHandle = UPackage::PackageDirtyStateChangedEvent.AddRaw(this, &FOrchestratorDerivedDirt::OnDirtyStateChanged);

	// A package can be dirtied before this module loads (PostEngineInit), and no event repeats that.
	for (TObjectIterator<UPackage> It; It; ++It)
	{
		Queue(*It);
	}
}

FOrchestratorDerivedDirt::~FOrchestratorDerivedDirt()
{
	UPackage::PackageMarkedDirtyEvent.Remove(MarkedDirtyHandle);
	UPackage::PackageDirtyStateChangedEvent.Remove(DirtyStateHandle);
	if (CleanTicker.IsValid())
	{
		FTSTicker::GetCoreTicker().RemoveTicker(CleanTicker);
	}
}

bool FOrchestratorDerivedDirt::IsDerived(const UPackage* Package)
{
	using namespace OrchestratorDerivedDirtPrivate;

	if (Package == nullptr)
	{
		return false;
	}

	// Only engine materials: a usage flag is the dirt the engine makes by itself, and any other engine asset changed is someone's edit.
	return Cast<UMaterial>(Package->FindAssetInPackage()) != nullptr && IsEngineContent(Package);
}

void FOrchestratorDerivedDirt::OnMarkedDirty(UPackage* Package, bool bWasDirty)
{
	Queue(Package);
}

void FOrchestratorDerivedDirt::OnDirtyStateChanged(UPackage* Package)
{
	Queue(Package);
}

void FOrchestratorDerivedDirt::Queue(UPackage* Package)
{
	if (Package == nullptr || !Package->IsDirty() || !IsDerived(Package))
	{
		return;
	}

	Queued.AddUnique(Package);
	// The flag is cleared on the next tick, not inside the event: the code that dirtied the package is still running.
	if (!CleanTicker.IsValid())
	{
		CleanTicker = FTSTicker::GetCoreTicker().AddTicker(FTickerDelegate::CreateRaw(this, &FOrchestratorDerivedDirt::CleanQueued));
	}
}

bool FOrchestratorDerivedDirt::CleanQueued(float DeltaTime)
{
	TArray<TWeakObjectPtr<UPackage>> Packages = MoveTemp(Queued);
	Queued.Reset();
	CleanTicker.Reset();
	for (const TWeakObjectPtr<UPackage>& Package : Packages)
	{
		if (Package.IsValid() && Package->IsDirty())
		{
			Package->SetDirtyFlag(false);
		}
	}

	return false;
}
