#pragma once

#include "Containers/Ticker.h"
#include "CoreMinimal.h"
#include "UObject/WeakObjectPtrTemplates.h"

class UPackage;

/**
 * Keeps the packages the editor dirties by itself, holding nothing anyone has to save, from ever reading as unsaved: engine
 * materials, which a PIE dirties by setting a usage flag. They brought the Save Content dialog up on every map change, and
 * refused every agent's editor close until editor_rebuild.py learned to throw them away. The in-memory copy is kept, only the
 * flag goes.
 */
class FOrchestratorDerivedDirt
{
public:
	FOrchestratorDerivedDirt();
	~FOrchestratorDerivedDirt();

private:
	static bool IsDerived(const UPackage* Package);
	void OnMarkedDirty(UPackage* Package, bool bWasDirty);
	void OnDirtyStateChanged(UPackage* Package);
	void Queue(UPackage* Package);
	bool CleanQueued(float DeltaTime);

	FDelegateHandle MarkedDirtyHandle;
	FDelegateHandle DirtyStateHandle;
	FTSTicker::FDelegateHandle CleanTicker;
	TArray<TWeakObjectPtr<UPackage>> Queued;
};
